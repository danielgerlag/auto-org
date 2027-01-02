using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace AutoOrg.Core;

/// <summary>
/// Restores runtime values that crossed a JSON boundary to the representation the kernel uses for their
/// declared `.aorg` type. JSON cannot tell `2.0` from `2` or a set from a list, so decoding is driven by the
/// message/state/parameter declaration rather than by the token shape.
/// </summary>
public static class OrgValueTypes
{
    /// <summary>Shape-only conversion: objects, arrays, and numbers become plain CLR values (int, long, or double).</summary>
    public static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(FromJson).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt32(out var i) ? i : e.TryGetInt64(out var l) ? (object)l : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw new JsonException($"Unsupported JSON value kind {e.ValueKind}.")
    };

    public static object? FromJson(JsonElement e, string? typeName) => Coerce(FromJson(e), typeName);

    public static object? FromJson(string json, string? typeName)
    {
        using var doc = JsonDocument.Parse(json);
        return FromJson(doc.RootElement, typeName);
    }

    /// <summary>
    /// Converts <paramref name="value"/> to the kernel representation of <paramref name="typeName"/>:
    /// Int → int (long beyond int range), Float → double, <c>Set&lt;T&gt;</c> → set of coerced members,
    /// <c>List&lt;T&gt;</c> → list of coerced elements, and a structured value in a Str/Id/Hash field → its compact JSON text.
    /// Values that cannot represent the type are returned unchanged.
    /// </summary>
    public static object? Coerce(object? value, string? typeName)
        => Coerce(value, typeName, state: false);

    public static object? CoerceState(object? value, string typeName)
        => Coerce(value, typeName, state: true);

    public static IEnumerable<object?> OrderedMembers(IEnumerable<object?> members)
        => members.OrderBy(MemberText, StringComparer.Ordinal);

    internal static string? MemberText(object? member) => member switch
    {
        null => null,
        0d or 0f => "0",
        IEnumerable and not string => StructuredText(member, sortKeys: true),
        _ => Convert.ToString(member, CultureInfo.InvariantCulture)
    };

    private static string StructuredText(object value, bool sortKeys)
    {
        try
        {
            return JsonSerializer.Serialize(JsonProjection(value, sortKeys), CompactJson);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or NotSupportedException)
        {
            throw new InvalidOperationException("Cannot represent structured value as JSON.", ex);
        }
    }

    public static object? JsonProjection(object? value, bool sortKeys = false) => value switch
    {
        0d or 0f => 0.0,
        IReadOnlyDictionary<string, object?> map => (sortKeys ? map.OrderBy(p => p.Key, StringComparer.Ordinal) : map.AsEnumerable())
            .ToDictionary(p => p.Key, p => JsonProjection(p.Value, sortKeys), StringComparer.Ordinal),
        ISet<string> or ISet<object?> => OrderedMembers((IEnumerable<object?>)value).Select(x => JsonProjection(x, sortKeys)).ToArray(),
        IEnumerable items and not string => items.Cast<object?>().Select(x => JsonProjection(x, sortKeys)).ToArray(),
        _ => value
    };

    // Nested collections and File descriptors are rebuilt on assignment and reload. Reference
    // equality would count a repeated insertion as a new member every time.
    private sealed class MemberComparer : IEqualityComparer<object?>
    {
        public static readonly MemberComparer Instance = new();
        public new bool Equals(object? x, object? y) => x is IEnumerable and not string
            ? y is IEnumerable and not string && MemberText(x) == MemberText(y)
            : object.Equals(x, y);
        public int GetHashCode(object? value) => value is IEnumerable and not string
            ? StringComparer.Ordinal.GetHashCode(MemberText(value)!) : value?.GetHashCode() ?? 0;
    }

    internal static object LiteralSet(IEnumerable<object?> values)
    {
        var members = values.Select(x => x is 0d or 0f ? 0.0 : x).ToList();
        return members.All(x => x is null or string)
            ? members.Cast<string?>().ToHashSet(StringComparer.Ordinal)
            : members.ToHashSet(MemberComparer.Instance);
    }

    public static object? CoerceSetMember(object? value, string typeName)
        => TryGetElementType(OrgFile.UnwrapOptionalType(typeName), "Set", out var element)
            ? CoerceState(value, element)
            : throw new InvalidOperationException($"Cannot add a member to {typeName}.");

    private static object? Coerce(object? value, string? typeName, bool state)
    {
        if (value is JsonElement je) value = FromJson(je);
        if (value is null || string.IsNullOrWhiteSpace(typeName)) return value;
        var type = OrgFile.UnwrapOptionalType(typeName);
        bool set = TryGetElementType(type, "Set", out var element);
        if (set || TryGetElementType(type, "List", out element))
        {
            if (AsSequence(value) is not { } items)
                return state ? throw new InvalidOperationException($"Expected a collection for {typeName}.") : value;
            var members = items.Select(item => Coerce(item, element, state));
            if (!set) return members.ToList();
            return OrgFile.UnwrapOptionalType(element) switch
            {
                "Int" or "Int64" or "Float" or "Double" or "Decimal" or "Bool" => members.ToHashSet(),
                "File" => members.ToHashSet(MemberComparer.Instance),
                _ when element.Contains('<') => members.ToHashSet(MemberComparer.Instance),
                _ => members.Select(x => x is null ? null : Convert.ToString(x, CultureInfo.InvariantCulture))
                    .ToHashSet(StringComparer.Ordinal)
            };
        }
        var result = type switch
        {
            "Int" or "Int64" => CoerceInt(value),
            "Float" or "Double" or "Decimal" => CoerceFloat(value),
            "File" => OrgFile.TryFromObject(value, out var file, out _) && file is not null ? file.ToDictionary() : value,
            "Str" or "Id" or "Hash" when state && (ExprEvaluator.IsNumeric(value) || value is bool)
                => Convert.ToString(value, CultureInfo.InvariantCulture),
            "Str" or "Id" or "Hash" when value is IEnumerable and not string => StructuredText(value, sortKeys: false),
            _ => value
        };
        if (!state) return result;
        if (value is double d && !double.IsFinite(d) || value is float f && !float.IsFinite(f))
            throw new InvalidOperationException($"Expected a finite number for {typeName}.");
        bool valid = type switch
        {
            "Int" => result is int,
            "Int64" => result is int or long,
            "Float" or "Double" or "Decimal" => result is double number && double.IsFinite(number),
            "Bool" => result is bool,
            "Str" or "Id" or "Hash" => result is string,
            "File" => OrgFile.TryFromObject(result, out _, out _),
            _ => true
        };
        return valid ? result : throw new InvalidOperationException($"Cannot represent '{value}' as {typeName}.");
    }

    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Dictionary<string, object?> CoerceFields(IReadOnlyDictionary<string, object?> values, IEnumerable<FieldDecl> decls)
        => CoerceFields(values, decls.Select(d => (d.Name, d.TypeName)));

    public static Dictionary<string, object?> CoerceFields(IReadOnlyDictionary<string, object?> values, IEnumerable<StateFieldDecl> decls)
    {
        var result = new Dictionary<string, object?>(values, StringComparer.Ordinal);
        foreach (var field in decls)
            if (values.TryGetValue(field.Name, out var value))
                result[field.Name] = CoerceState(value, field.TypeName);
        return result;
    }

    /// <summary>Coerces declared fields to their types; undeclared fields only lose any <see cref="JsonElement"/> wrapper.</summary>
    public static Dictionary<string, object?> CoerceFields(IReadOnlyDictionary<string, object?> values, IEnumerable<(string Name, string TypeName)> decls)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, type) in decls) types[name] = type;
        var result = new Dictionary<string, object?>(values.Count, StringComparer.Ordinal);
        foreach (var (name, value) in values)
            result[name] = Coerce(value, types.GetValueOrDefault(name));
        return result;
    }

    /// <summary>Check external fields against the active schema before routing, key selection or state coercion.</summary>
    public static void ValidateIngressPayload(OrgSpec spec, string msgType, IReadOnlyDictionary<string, object?> payload)
    {
        var declaration = spec.Messages.FirstOrDefault(m => m.Name == msgType);
        if (declaration is null) return; // Timers and reminders have synthetic message types.
        foreach (var field in declaration.Fields)
        {
            if (!payload.TryGetValue(field.Name, out var value)) continue;
            if (!Valid(field.TypeName, value))
                throw new OrgValueTypeException(msgType, field.Name, field.TypeName, value, "Invalid field value.");
        }

        bool Valid(string typeName, object? value)
        {
            if (value is JsonElement json) value = FromJson(json);
            if (value is null) return OrgFile.IsOptionalType(typeName);
            var type = OrgFile.UnwrapOptionalType(typeName);
            if (TryGetElementType(type, "List", out var element) || TryGetElementType(type, "Set", out element))
                return AsSequence(value) is { } items && items.All(v => Valid(element, v));
            return type switch
            {
                "Int" => CoerceInt(value) is int,
                "Int64" => CoerceInt(value) is int or long,
                "Float" or "Double" or "Decimal" => CoerceFloat(value) is double d && double.IsFinite(d),
                "Bool" => value is bool,
                "Str" or "Hash" => value is string,
                "Id" => value is string id && !string.IsNullOrWhiteSpace(id),
                _ => spec.Enums.FirstOrDefault(e => e.Name == type) is not { } decl ||
                    value is string text && decl.Values.Contains(text, StringComparer.Ordinal)
            };
        }
    }

    /// <summary>
    /// Coerces a message payload to its declared field types: the boundary where values enter the org. A declared
    /// `Int` field must then hold a 32-bit int, the only `Int` the kernel's checked arithmetic and every verifier
    /// model (a wider integer would silently compute in doubles), so any other value is rejected.
    /// </summary>
    /// <exception cref="OrgValueTypeException">A declared `Int` field holds something other than a 32-bit integer.</exception>
    public static Dictionary<string, object?> CoercePayload(IReadOnlyDictionary<string, object?> payload, MsgDecl msg)
    {
        var result = CoerceFields(payload, msg.Fields);
        foreach (var f in msg.Fields)
        {
            var type = OrgFile.UnwrapOptionalType(f.TypeName);
            if (!result.TryGetValue(f.Name, out var v) || v is null) continue;
            if (type == "Int" && v is not int)
                throw new OrgValueTypeException(msg.Name, f.Name, f.TypeName, v);
            ValidateFileValue(msg.Name, f.Name, f.TypeName, v);
        }
        return result;
    }

    private static void ValidateFileValue(string subject, string field, string typeName, object? v)
    {
        if (v is null) return;
        if (OrgFile.IsFileType(typeName))
        {
            if (!OrgFile.TryFromObject(v, out _, out var err))
                throw new OrgValueTypeException(subject, field, typeName, v, err);
        }
        else if (OrgFile.IsFileListType(typeName))
        {
            if (v is not IList<object?> items)
                throw new OrgValueTypeException(subject, field, typeName, v, $"Expected a list of File descriptors (got {v.GetType().Name}).");
            for (int i = 0; i < items.Count; i++)
            {
                if (!OrgFile.TryFromObject(items[i], out _, out var err))
                    throw new OrgValueTypeException(subject, $"{field}[{i}]", "File", items[i], err);
            }
        }
    }

    /// <summary>Coerces an envelope's payload to its declared message type (<see cref="CoercePayload"/>); undeclared message types (timers, reminders) pass through.</summary>
    /// <exception cref="OrgValueTypeException">A declared `Int` field holds something other than a 32-bit integer.</exception>
    public static OrgEnvelope CoerceEnvelope(OrgEnvelope env, IReadOnlyDictionary<string, MsgDecl> messages)
        => messages.TryGetValue(env.MsgType, out var decl) ? env with { Payload = CoercePayload(env.Payload, decl) } : env;

    /// <summary>
    /// Coerces an extern or pre-commit tool return value to its declared return type and validates that a declared
    /// `Int` return holds a 32-bit integer (null is allowed only for optional results).
    /// </summary>
    /// <exception cref="OrgValueTypeException">A declared `Int` return value holds something other than a 32-bit integer.</exception>
    public static object? CoerceReturnValue(string subject, string returnType, object? value)
    {
        var coerced = Coerce(value, returnType);
        var baseType = OrgFile.UnwrapOptionalType(returnType);
        if (baseType == "Int" && coerced is not int && !(coerced is null && OrgFile.IsOptionalType(returnType)))
            throw new OrgValueTypeException(subject, "result", returnType, coerced);
        ValidateFileValue(subject, "result", returnType, coerced);
        return coerced;
    }

    /// <summary>
    /// Checks a result an actor turn binds to a variable against its whole declared type, because every verifier
    /// assumes that variable holds a value of that type. Numbers and booleans returned for a text type become their
    /// invariant text. Types the kernel does not know pass through.
    /// </summary>
    /// <exception cref="OrgValueTypeException">The value cannot represent <paramref name="returnType"/>.</exception>
    public static object? ValidateReturnValue(string subject, string returnType, object? value,
        IReadOnlyDictionary<string, IReadOnlyList<string>> enums)
    {
        try
        {
            var coerced = CoerceReturnValue(subject, returnType, value);
            if (OrgFile.ContainsFileType(returnType)) return coerced;
            // HTTP adapters and generated contracts carry some collections as JSON text.
            var raw = value is JsonElement json ? FromJson(json) : value;
            return CheckReturn(subject, "result", returnType, DecodeCollectionText(returnType, raw), enums);
        }
        catch (InvalidOperationException ex)
        {
            throw new OrgValueTypeException(subject, "result", returnType, value, ex.Message);
        }
    }

    private static object? CheckReturn(string subject, string field, string typeName, object? value,
        IReadOnlyDictionary<string, IReadOnlyList<string>> enums)
    {
        var type = OrgFile.UnwrapOptionalType(typeName);
        if (value is JsonElement json) value = FromJson(json);
        bool collection = TryGetElementType(type, "List", out var element) || TryGetElementType(type, "Set", out element);
        bool text = type is "Str" or "Id" or "Hash" or "Role";
        enums.TryGetValue(type, out var members);
        if (!collection && !text && members is null && type is not ("Int" or "Int64" or "Float" or "Double" or "Decimal" or "Bool"))
            return Coerce(value, typeName);

        OrgValueTypeException Invalid(string detail) => new(subject, field, typeName, value, detail);
        string Shown() => value switch
        {
            string s => $"'{s}'",
            IFormattable f => $"'{f.ToString(null, CultureInfo.InvariantCulture)}'",
            _ => $"a {value!.GetType().Name}"
        };

        if (value is null)
            return OrgFile.IsOptionalType(typeName) ? null : throw Invalid("A value is required but the result was null.");
        if (value is Enum member) value = member.ToString();
        else if (value is sbyte or byte or short or ushort) value = Convert.ToInt32(value, CultureInfo.InvariantCulture);
        else if (value is uint u) value = (long)u;
        else if (value is ulong ul && ul <= long.MaxValue) value = (long)ul;
        else if (value is char c) value = c.ToString();

        if (collection)
        {
            if (AsSequence(value) is not { } items) throw Invalid($"Expected a collection but got {Shown()}.");
            var checkedItems = items.Select((item, i) => CheckReturn(subject, $"{field}[{i}]", element, item, enums)).ToList();
            return Coerce(checkedItems, type);
        }
        if (text)
        {
            return value switch
            {
                string => value,
                bool or int or long or ulong => Convert.ToString(value, CultureInfo.InvariantCulture),
                double or float or decimal => Convert.ToString(CoerceFloat(value), CultureInfo.InvariantCulture),
                IEnumerable => StructuredText(value, sortKeys: false),
                _ => throw Invalid($"Expected text but got {Shown()}.")
            };
        }
        if (members is not null)
            return value is string name && members.Contains(name, StringComparer.Ordinal)
                ? name : throw Invalid($"Expected one of {string.Join(", ", members)} but got {Shown()}.");
        switch (type)
        {
            case "Bool":
                return value is bool ? value : throw Invalid($"Expected a boolean but got {Shown()}.");
            case "Int" or "Int64":
                var whole = CoerceInt(value);
                return whole is int || type == "Int64" && whole is long
                    ? whole : throw Invalid($"Expected a {(type == "Int" ? 32 : 64)}-bit integer but got {Shown()}.");
            default:
                return CoerceFloat(value) is double d && double.IsFinite(d)
                    ? d : throw Invalid($"Expected a finite number but got {Shown()}.");
        }
    }

    /// <summary>
    /// Reads the text output of a transport that only carries text (a command's stdout, an MCP text block) as a value
    /// of <paramref name="typeName"/>. Text that does not spell such a value is returned unchanged, so validation
    /// reports it.
    /// </summary>
    public static object? DecodeTextResult(string? typeName, object? value)
        => value is string raw ? DecodeScalarText(OrgFile.UnwrapOptionalType(typeName), raw) ?? DecodeCollectionText(typeName, raw) : value;

    /// <summary>The element type of a <c>List&lt;T&gt;</c> or <c>Set&lt;T&gt;</c> type, else null.</summary>
    public static string? CollectionElementType(string? typeName)
    {
        var type = OrgFile.UnwrapOptionalType(typeName);
        return TryGetElementType(type, "List", out var element) || TryGetElementType(type, "Set", out element) ? element : null;
    }

    /// <summary>Reads JSON array text for a collection type; any other value is returned unchanged.</summary>
    public static object? DecodeCollectionText(string? typeName, object? value)
    {
        if (value is not string raw || OrgFile.ContainsFileType(typeName) || CollectionElementType(typeName) is null) return value;
        var text = raw.Trim();
        if (!text.StartsWith('[')) return value;
        try { return FromJson(text, null); }
        catch (Exception ex) when (ex is JsonException or FormatException) { return value; }
    }

    /// <summary>The number or boolean <paramref name="text"/> spells for <paramref name="type"/>, or null.</summary>
    public static object? DecodeScalarText(string type, string text)
    {
        text = text.Trim();
        switch (type)
        {
            case "Bool":
                if (text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                return null;
            case "Int" or "Int64":
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)
                    ? CoerceInt(whole) : null;
            case "Float" or "Double" or "Decimal":
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                    ? CoerceFloat(d) : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Checks a message an agent emits. Every declared field must be present and hold a value of its type, which is
    /// what the verifiers assume of agent output.
    /// </summary>
    /// <exception cref="OrgValueTypeException">A required field is missing or a field holds an invalid value.</exception>
    public static void ValidateEmittedPayload(OrgSpec spec, MsgDecl message, IReadOnlyDictionary<string, object?> payload)
    {
        foreach (var field in message.Fields)
        {
            var value = payload.GetValueOrDefault(field.Name);
            if (value is null && !OrgFile.IsOptionalType(field.TypeName))
                throw new OrgValueTypeException(message.Name, field.Name, field.TypeName, null, "Missing required field.");
            var type = OrgFile.UnwrapOptionalType(field.TypeName);
            if (value is not null && spec.Enums.FirstOrDefault(e => e.Name == type) is { } decl
                && !(value is string name && decl.Values.Contains(name, StringComparer.Ordinal)))
                throw new OrgValueTypeException(message.Name, field.Name, field.TypeName, value,
                    $"Expected one of {string.Join(", ", decl.Values)}.");
        }
        ValidateIngressPayload(spec, message.Name, payload);
    }

    /// <summary>A deterministic value of <paramref name="typeName"/> for stand-ins such as simulators and mocks.</summary>
    public static object? SampleValue(string? typeName, IEnumerable<EnumDecl> enums, string text = "Passed")
    {
        var type = OrgFile.UnwrapOptionalType(typeName);
        if (TryGetElementType(type, "List", out _) || TryGetElementType(type, "Set", out _)) return new List<object?>();
        return type switch
        {
            "Int" or "Int64" => 0,
            "Float" or "Double" or "Decimal" => 0.0,
            "Bool" => false,
            _ => enums.FirstOrDefault(e => e.Name == type) is { Values.Count: > 0 } decl ? decl.Values[0] : text
        };
    }

    /// <summary>The declared enums of <paramref name="spec"/> by name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> EnumValues(OrgSpec spec)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var e in spec.Enums) map[e.Name] = e.Values;
        return map;
    }

    /// <summary>Coerces persisted outbox tool arguments to the op's declared parameter types.</summary>
    public static IReadOnlyDictionary<string, object?> CoerceToolArgs(OrgSpec spec, string toolName, string opName, IReadOnlyDictionary<string, object?> args)
        => spec.Tools.FirstOrDefault(t => t.Name == toolName)?.OpDecls.FirstOrDefault(o => o.Name == opName) is { } op
            ? CoerceFields(args, op.Params)
            : args;

    private static bool TryGetElementType(string type, string generic, out string element)
    {
        element = "";
        if (type.Length <= generic.Length + 2 || !type.StartsWith(generic, StringComparison.Ordinal)
            || type[generic.Length] != '<' || type[^1] != '>') return false;
        element = type[(generic.Length + 1)..^1].Trim();
        return true;
    }

    private static IEnumerable<object?>? AsSequence(object value)
        => value is string or IDictionary or IReadOnlyDictionary<string, object?> ? null
            : value is IEnumerable e ? e.Cast<object?>() : null;

    private static object CoerceInt(object value) => value switch
    {
        int => value,
        long l => l is >= int.MinValue and <= int.MaxValue ? (int)l : (object)l,
        double d when IsIntegral(d) => d is >= int.MinValue and <= int.MaxValue ? (int)d : d is >= long.MinValue and < 9.2233720368547758E+18 ? (object)(long)d : value,
        decimal m when decimal.Truncate(m) == m => m is >= int.MinValue and <= int.MaxValue ? (int)m : m is >= long.MinValue and <= long.MaxValue ? (object)(long)m : value,
        _ => value
    };

    private static object CoerceFloat(object value) => value switch
    {
        0d or 0f or 0m => 0.0,
        double => value,
        int i => (double)i,
        long l => (double)l,
        float f => (double)f,
        decimal m => (double)m,
        _ => value
    };

    private static bool IsIntegral(double d) => !double.IsNaN(d) && !double.IsInfinity(d) && Math.Floor(d) == d;
}

/// <summary>A message field value that cannot be represented in its declared .aorg type.</summary>
public sealed class OrgValueTypeException : Exception
{
    public string MsgType { get; }
    public string Field { get; }

    public OrgValueTypeException(string msgType, string field, string typeName, object? value)
        : base($"{msgType}.{field} is declared {typeName} but holds '{value}' ({value?.GetType().Name}); an {typeName} must be a 32-bit integer.")
    {
        MsgType = msgType;
        Field = field;
    }

    public OrgValueTypeException(string msgType, string field, string typeName, object? value, string? detail)
        : base(string.IsNullOrWhiteSpace(detail)
            ? $"{msgType}.{field} is declared {typeName} but holds '{value}' ({value?.GetType().Name})."
            : $"{msgType}.{field} is declared {typeName}: {detail}")
    {
        MsgType = msgType;
        Field = field;
    }
}
