using System.Collections;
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
    /// Int → int (long beyond int range), Float → double, <c>Set&lt;T&gt;</c> → ordinal <c>HashSet&lt;string&gt;</c>,
    /// <c>List&lt;T&gt;</c> → list of coerced elements, and a structured value in a Str/Id/Hash field → its compact JSON text.
    /// Values that cannot represent the type are returned unchanged.
    /// </summary>
    public static object? Coerce(object? value, string? typeName)
    {
        if (value is JsonElement je) value = FromJson(je);
        if (value is null || string.IsNullOrWhiteSpace(typeName)) return value;
        var type = OrgFile.UnwrapOptionalType(typeName);
        if (TryGetElementType(type, "Set", out var setElement)) return CoerceSet(value, setElement);
        if (TryGetElementType(type, "List", out var listElement))
            return AsSequence(value) is { } items ? items.Select(item => Coerce(item, listElement)).ToList() : value;
        return type switch
        {
            "Int" or "Int64" => CoerceInt(value),
            "Float" or "Double" or "Decimal" => CoerceFloat(value),
            "File" => OrgFile.TryFromObject(value, out var file, out _) && file is not null ? file.ToDictionary() : value,
            "Str" or "Id" or "Hash" when value is IEnumerable and not string => JsonSerializer.Serialize(value, CompactJson),
            _ => value
        };
    }

    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Dictionary<string, object?> CoerceFields(IReadOnlyDictionary<string, object?> values, IEnumerable<FieldDecl> decls)
        => CoerceFields(values, decls.Select(d => (d.Name, d.TypeName)));

    public static Dictionary<string, object?> CoerceFields(IReadOnlyDictionary<string, object?> values, IEnumerable<StateFieldDecl> decls)
        => CoerceFields(values, decls.Select(d => (d.Name, d.TypeName)));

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
    /// Coerces a persisted envelope's payload to its declared field types without rejecting out-of-range `Int` values.
    /// Used only when replaying legacy stashed envelopes persisted before the int32 boundary check.
    /// </summary>
    public static OrgEnvelope CoerceEnvelopeLenient(OrgEnvelope env, IReadOnlyDictionary<string, MsgDecl> messages)
        => messages.TryGetValue(env.MsgType, out var decl) ? env with { Payload = CoerceFields(env.Payload, decl.Fields) } : env;

    /// <summary>
    /// Coerces an extern or pre-commit tool return value to its declared return type and validates that a declared
    /// `Int` return holds a 32-bit integer (null is allowed for nullable or absent results).
    /// </summary>
    /// <exception cref="OrgValueTypeException">A declared `Int` return value holds something other than a 32-bit integer.</exception>
    public static object? CoerceReturnValue(string subject, string returnType, object? value)
    {
        var coerced = Coerce(value, returnType);
        var baseType = OrgFile.UnwrapOptionalType(returnType);
        if (baseType == "Int" && coerced is not (null or int))
            throw new OrgValueTypeException(subject, "result", returnType, coerced);
        ValidateFileValue(subject, "result", returnType, coerced);
        return coerced;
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

    // Set members are compared by their string form (ExprEvaluator `in`, `+=`, set literals), so elements are
    // coerced to their declared type first and then rendered the same way the evaluator renders them.
    private static object CoerceSet(object value, string elementType)
    {
        if (value is HashSet<string> { Comparer: var c } existing && ReferenceEquals(c, StringComparer.Ordinal)) return existing;
        if (AsSequence(value) is not { } items) return value;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
            if (Coerce(item, elementType)?.ToString() is { } member) set.Add(member);
        return set;
    }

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
