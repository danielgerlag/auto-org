using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>Maps <c>.aorg</c> types to tool JSON Schemas, and model-supplied arguments back to <c>.aorg</c> values.</summary>
internal static class ToolArguments
{
    public static object FieldSchema(string aorgType, string name)
    {
        if (OrgFile.IsFileType(aorgType))
            return new { type = "string", description = $"{name} (File — pass the file's 'id' from the inbound message, a tool result, or create_file)" };
        if (OrgFile.IsFileListType(aorgType))
            return new { type = "array", items = new { type = "string" }, description = $"{name} (List<File> — array of file 'id' values)" };
        var unwrapped = OrgFile.UnwrapOptionalType(aorgType);
        if (unwrapped.Length > 6 && unwrapped.StartsWith("List<", StringComparison.Ordinal) && unwrapped[^1] == '>')
            return new { type = "array", items = new { type = JsonType(unwrapped[5..^1]) }, description = $"{name} ({aorgType})" };
        return new { type = JsonType(unwrapped), description = $"{name} ({aorgType})" };
    }

    public static string JsonType(string aorgType) => OrgFile.UnwrapOptionalType(aorgType) switch
    {
        "Int" => "integer",
        "Bool" => "boolean",
        "Float" => "number",
        _ => "string"
    };

    /// <summary>The schema of an emitted field. Unlike tool parameters, it describes every type the runtime validates.</summary>
    public static object EmitFieldSchema(OrgSpec spec, string aorgType, string name)
    {
        if (OrgFile.ContainsFileType(aorgType)) return FieldSchema(aorgType, name);
        var type = OrgFile.UnwrapOptionalType(aorgType);
        var description = $"{name} ({aorgType})";
        if (OrgValueTypes.CollectionElementType(type) is { } element)
            return new { type = "array", items = EmitItemSchema(spec, element), description };
        if (spec.Enums.FirstOrDefault(e => e.Name == type) is { Values.Count: > 0 } decl)
            return new { type = "string", @enum = decl.Values, description };
        return new { type = EmitJsonType(type), description };
    }

    private static object EmitItemSchema(OrgSpec spec, string aorgType)
    {
        var type = OrgFile.UnwrapOptionalType(aorgType);
        if (OrgValueTypes.CollectionElementType(type) is { } element) return new { type = "array", items = EmitItemSchema(spec, element) };
        if (spec.Enums.FirstOrDefault(e => e.Name == type) is { Values.Count: > 0 } decl) return new { type = "string", @enum = decl.Values };
        return new { type = EmitJsonType(type) };
    }

    private static string EmitJsonType(string type) => type switch
    {
        "Int" or "Int64" => "integer",
        "Bool" => "boolean",
        "Float" or "Double" or "Decimal" => "number",
        _ => "string"
    };

    /// <summary>
    /// Reads an emitted field. Numbers and booleans spelled as text are accepted, and so are numbers and booleans
    /// given for text. Any other value stays as given for
    /// <see cref="OrgValueTypes.ValidateEmittedPayload"/> to judge.
    /// </summary>
    public static object? ExtractEmitted(OrgSpec spec, AIFunctionArguments args, string name, string aorgType)
    {
        if (!args.TryGetValue(name, out var raw) || raw is null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            return null;
        if (OrgFile.ContainsFileType(aorgType)) return Extract(args, name, aorgType);
        var type = OrgFile.UnwrapOptionalType(aorgType);
        bool typed = OrgValueTypes.CollectionElementType(type) is not null || EmitJsonType(type) != "string"
            || type is "Str" or "Id" or "Hash" || spec.Enums.Any(e => e.Name == type);
        if (!typed) return Extract(args, name, aorgType);
        return Emitted(raw is JsonElement je ? OrgValueTypes.FromJson(je) : raw, aorgType);
    }

    private static object? Emitted(object? value, string aorgType)
    {
        if (value is JsonElement json) value = OrgValueTypes.FromJson(json);
        if (value is null) return null;
        var type = OrgFile.UnwrapOptionalType(aorgType);
        if (OrgValueTypes.CollectionElementType(type) is { } element)
        {
            value = OrgValueTypes.DecodeCollectionText(type, value);
            return value is System.Collections.IEnumerable items and not string and not System.Collections.IDictionary
                ? items.Cast<object?>().Select(item => Emitted(item, element)).ToList()
                : value;
        }
        if (EmitJsonType(type) != "string")
            return value is string text ? OrgValueTypes.DecodeScalarText(type, text) ?? value : value;
        // Objects and lists given for text stay as they are, so validation rejects them.
        return type is "Str" or "Id" or "Hash" && value is not (string or System.Collections.IEnumerable)
            ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
            : value;
    }

    public static object? Extract(AIFunctionArguments args, string name, string aorgType)
    {
        if (!args.TryGetValue(name, out var raw) || raw is null) return null;
        if (OrgFile.ContainsFileType(aorgType))
        {
            if (raw is JsonElement fje)
                return OrgValueTypes.FromJson(fje);
            return raw;
        }
        var unwrapped = OrgFile.UnwrapOptionalType(aorgType);
        if (raw is JsonElement je)
        {
            if (unwrapped.StartsWith("List<", StringComparison.Ordinal))
                return OrgValueTypes.FromJson(je);
            return unwrapped switch
            {
                "Int" => je.ValueKind == JsonValueKind.Number ? je.GetInt32() : int.Parse(je.GetString() ?? "0"),
                "Bool" => je.ValueKind == JsonValueKind.True || (je.ValueKind == JsonValueKind.String && bool.Parse(je.GetString()!)),
                "Float" => je.ValueKind == JsonValueKind.Number ? je.GetDouble() : double.Parse(je.GetString() ?? "0"),
                _ => je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText()
            };
        }
        return unwrapped switch
        {
            "Int" => Convert.ToInt32(raw),
            "Bool" => Convert.ToBoolean(raw),
            "Float" => Convert.ToDouble(raw),
            _ => raw.ToString()
        };
    }
}


internal sealed class OrgDynamicAIFunction(
    string name,
    string description,
    JsonElement schema,
    Func<AIFunctionArguments, CancellationToken, ValueTask<object?>> handler) : AIFunction
{
    public override string Name => name;
    public override string Description => description;
    public override JsonElement JsonSchema => schema;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        => handler(arguments, cancellationToken);
}
