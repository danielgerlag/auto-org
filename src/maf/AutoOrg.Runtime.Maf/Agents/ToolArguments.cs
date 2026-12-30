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
