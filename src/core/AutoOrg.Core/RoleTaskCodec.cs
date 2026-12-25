using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoOrg.Core;

public sealed record RoleTaskResponseFieldSchema(
    string Name,
    string Type,
    bool Optional,
    object? DefaultValue,
    IReadOnlyList<string>? Options = null);

public sealed record RoleTaskSchema(
    string TaskName,
    string Prompt,
    IReadOnlyList<RoleTaskResponseFieldSchema> ResponseFields,
    bool HasAuthorizationRule);

/// <summary>
/// Pure Plane 1 schema, validation, canonical response hashing, authorization evaluation,
/// and envelope materialization for declared <c>task</c> definitions.
/// </summary>
public static class RoleTaskCodec
{
    public const string ResponseHashDomain = "autoorg.role_task_response.v1";

    public static readonly HashSet<string> ReservedResponseFieldNames = new(StringComparer.Ordinal)
    {
        "role",
        "principal",
        "hash"
    };

    public static bool IsSupportedResponseType(OrgSpec spec, string typeName)
        => typeName is "Bool" or "Int" or "Float" or "Str"
           || OrgFile.IsFileType(typeName)
           || OrgFile.IsFileListType(typeName)
           || spec.Enums.Any(e => e.Name == typeName && e.Values.Count > 0);

    public static RoleTaskSchema BuildSchema(OrgSpec spec, RoleTaskDecl task)
    {
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        var empty = new Dictionary<string, object?>(StringComparer.Ordinal);
        var fields = new List<RoleTaskResponseFieldSchema>(task.ResponseFields.Count);
        foreach (var f in task.ResponseFields)
        {
            object? defVal = f.DefaultValue is null ? null : ExprEvaluator.Evaluate(f.DefaultValue, empty);
            enums.TryGetValue(f.TypeName, out var opts);
            fields.Add(new RoleTaskResponseFieldSchema(
                f.Name,
                f.TypeName,
                f.IsOptional,
                defVal,
                opts));
        }
        return new RoleTaskSchema(task.Name, task.Prompt, fields, task.AuthorizesWhen is not null);
    }

    public static bool TryValidateResponse(
        OrgSpec spec,
        RoleTaskDecl task,
        IReadOnlyDictionary<string, object?>? rawResponse,
        out Dictionary<string, object?> coerced,
        out string error)
    {
        coerced = new Dictionary<string, object?>(StringComparer.Ordinal);
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        var declared = task.ResponseFields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var empty = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (rawResponse is not null)
        {
            foreach (var k in rawResponse.Keys)
            {
                if (!declared.ContainsKey(k))
                {
                    error = $"Unknown response field '{k}' for task '{task.Name}'.";
                    return false;
                }
            }
        }

        foreach (var f in task.ResponseFields)
        {
            bool supplied = rawResponse is not null
                && rawResponse.TryGetValue(f.Name, out var rawVal)
                && rawVal is not null
                && !(rawVal is JsonElement je && je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined);

            object? val;
            if (!supplied)
            {
                if (!f.IsOptional || f.DefaultValue is null)
                {
                    error = $"Missing required response field '{f.Name}' ({f.TypeName}) for task '{task.Name}'.";
                    return false;
                }
                val = ExprEvaluator.Evaluate(f.DefaultValue, empty);
            }
            else
            {
                val = rawResponse![f.Name];
                if (val is JsonElement jval) val = OrgValueTypes.FromJson(jval);
            }

            if (!TryCoerceFieldValue(f, val, enums, out var typedVal, out error))
                return false;

            coerced[f.Name] = typedVal;
        }

        error = "";
        return true;
    }

    private static bool TryCoerceFieldValue(
        RoleTaskResponseFieldDecl field,
        object? value,
        Dictionary<string, IReadOnlyList<string>> enums,
        out object typedVal,
        out string error)
    {
        typedVal = "";
        if (value is null)
        {
            error = $"Response field '{field.Name}' ({field.TypeName}) cannot be null.";
            return false;
        }

        switch (field.TypeName)
        {
            case "Bool":
                if (value is bool b) { typedVal = b; error = ""; return true; }
                error = $"Response field '{field.Name}' must be a Bool.";
                return false;

            case "Int":
                var ci = OrgValueTypes.Coerce(value, "Int");
                if (ci is int i) { typedVal = i; error = ""; return true; }
                error = $"Response field '{field.Name}' must be a 32-bit Int.";
                return false;

            case "Float":
                var cf = OrgValueTypes.Coerce(value, "Float");
                if (cf is double d && double.IsFinite(d)) { typedVal = d; error = ""; return true; }
                error = $"Response field '{field.Name}' must be a finite Float.";
                return false;

            case "Str":
                if (value is string s) { typedVal = s; error = ""; return true; }
                error = $"Response field '{field.Name}' must be a Str.";
                return false;

            default:
                if (OrgFile.IsFileType(field.TypeName))
                {
                    if (OrgFile.TryFromObject(value, out var file, out var ferr) && file is not null)
                    {
                        typedVal = file.ToDictionary();
                        error = "";
                        return true;
                    }
                    error = $"Response field '{field.Name}' must be a valid File ({ferr}).";
                    return false;
                }
                if (OrgFile.IsFileListType(field.TypeName))
                {
                    if (value is not System.Collections.IEnumerable seq || value is string || value is System.Collections.IDictionary)
                    {
                        error = $"Response field '{field.Name}' must be a List<File>.";
                        return false;
                    }
                    var list = new List<object?>();
                    foreach (var item in seq)
                    {
                        if (!OrgFile.TryFromObject(item, out var f, out var ferr) || f is null)
                        {
                            error = $"Response field '{field.Name}' contains an invalid File ({ferr}).";
                            return false;
                        }
                        list.Add(f.ToDictionary());
                    }
                    typedVal = list;
                    error = "";
                    return true;
                }
                if (enums.TryGetValue(field.TypeName, out var variants))
                {
                    if (value is string ev && variants.Contains(ev, StringComparer.Ordinal))
                    {
                        typedVal = ev;
                        error = "";
                        return true;
                    }
                    error = $"Response field '{field.Name}' must be one of [{string.Join(", ", variants)}].";
                    return false;
                }
                error = $"Unsupported response field type '{field.TypeName}' on field '{field.Name}'.";
                return false;
        }
    }

    /// <summary>
    /// Canonical SHA-256 hex digest of a validated role_task response, matching Python bit-for-bit.
    /// </summary>
    public static string ComputeResponseSha256(RoleTaskDecl task, IReadOnlyDictionary<string, object?> response)
    {
        var parts = new List<string>(1 + task.ResponseFields.Count * 2) { ResponseHashDomain };
        foreach (var f in task.ResponseFields.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var val = response.GetValueOrDefault(f.Name);
            parts.Add(f.Name);
            parts.Add(EncodeTypedValue(f.TypeName, val));
        }
        var canonical = IngressLane.EncodeLengthPrefixed(parts.ToArray());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string EncodeFile(OrgFile f)
        => "file:" + IngressLane.EncodeLengthPrefixed(
            f.Id,
            f.Sha256,
            f.MediaType,
            f.Filename ?? "",
            f.SizeBytes.ToString(CultureInfo.InvariantCulture));

    private static string EncodeTypedValue(string typeName, object? value)
    {
        if (OrgFile.IsFileType(typeName))
        {
            if (OrgFile.TryFromObject(value, out var f, out _) && f is not null)
                return EncodeFile(f);
            return "file:null";
        }
        if (OrgFile.IsFileListType(typeName) && value is System.Collections.IEnumerable seq and not string)
        {
            var items = new List<string>();
            foreach (var item in seq)
            {
                if (OrgFile.TryFromObject(item, out var f, out _) && f is not null)
                    items.Add(EncodeFile(f));
            }
            return "files:" + IngressLane.EncodeLengthPrefixed(items.ToArray());
        }
        return typeName switch
        {
            "Bool" => (bool)value! ? "b:true" : "b:false",
            "Int" => "i:" + Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            "Float" => "f:" + FormatCanonicalFloat(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            "Str" => "s:" + (string)value!,
            _ => "e:" + (string)value!
        };
    }

    private static string FormatCanonicalFloat(double d)
    {
        if (d == 0.0) return "0.0";
        var s = d.ToString("R", CultureInfo.InvariantCulture).ToLowerInvariant();
        if (s.IndexOfAny(['.', 'e']) < 0) s += ".0";
        return s;
    }

    public static bool EvaluatesAuthorizesWhen(
        OrgSpec spec,
        RoleTaskDecl task,
        IReadOnlyDictionary<string, object?> response)
    {
        if (task.AuthorizesWhen is null) return false;
        var env = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var f in task.ResponseFields)
            if (response.TryGetValue(f.Name, out var v)) env[f.Name] = v;
        try
        {
            return ExprEvaluator.Evaluate(task.AuthorizesWhen, env) is true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
        {
            return false;
        }
    }

    public static Dictionary<string, object?> MaterializeResponsePayload(
        ActorDecl? actor,
        string actorKey,
        string resolvedRole,
        string principalId,
        string boundHash,
        IReadOnlyDictionary<string, object?> coercedResponse)
    {
        var payload = new Dictionary<string, object?>(coercedResponse, StringComparer.Ordinal);
        if (actor?.KeyBy is { } key)
        {
            if (ReservedResponseFieldNames.Contains(key.Name))
                throw new InvalidOperationException($"Actor key '{key.Name}' conflicts with role-task response metadata.");
            payload[key.Name] = DecodeActorKey(key, actorKey);
        }
        payload["role"] = resolvedRole;
        payload["principal"] = principalId;
        payload["hash"] = boundHash;
        return payload;
    }

    public static Dictionary<string, object?> MaterializeTimeoutPayload(
        ActorDecl? actor,
        string actorKey,
        string expiredRole,
        string taskName,
        string boundHash)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (actor?.KeyBy is { } key)
        {
            if (key.Name is "role" or "task" or "hash")
                throw new InvalidOperationException($"Actor key '{key.Name}' conflicts with role-task timeout metadata.");
            payload[key.Name] = DecodeActorKey(key, actorKey);
        }
        payload["role"] = expiredRole;
        payload["task"] = taskName;
        payload["hash"] = boundHash;
        return payload;
    }

    internal static object? DecodeActorKey(FieldDecl key, object? value)
    {
        var type = OrgFile.UnwrapOptionalType(key.TypeName);
        if (value is not string text)
        {
            if (type is not ("Int" or "Int64" or "Float" or "Double" or "Decimal" or "Bool")) return value;
            var coerced = OrgValueTypes.Coerce(value, type);
            return IngressLane.CanonicalKey(coerced) == IngressLane.CanonicalKey(value) ? coerced : value;
        }
        object? typed = type switch
        {
            "Bool" when text is "true" or "false" => text == "true",
            "Int" when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
            "Int64" when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => OrgValueTypes.Coerce(l, type),
            "Float" or "Double" or "Decimal" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => null
        };
        // Preserve singleton and opaque keys, and never change the addressed instance.
        return typed is not null && IngressLane.CanonicalKey(typed) == text ? typed : text;
    }

    /// <summary>
    /// Builds a valid deterministic response for auto-response handlers (`--role-tasks auto`, CLI, tests).
    /// When <paramref name="task"/> declares <c>authorizes when</c>, attempts to pick a Bool/enum combination
    /// matching <paramref name="preferAuthorize"/>.
    /// </summary>
    public static Dictionary<string, object?> BuildDefaultResponse(OrgSpec spec, RoleTaskDecl task, bool preferAuthorize = true)
    {
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        var empty = new Dictionary<string, object?>(StringComparer.Ordinal);

        object BaseValue(RoleTaskResponseFieldDecl f, bool positive)
        {
            if (f.IsOptional && f.DefaultValue is not null)
                return ExprEvaluator.Evaluate(f.DefaultValue, empty) ?? "";
            return f.TypeName switch
            {
                "Bool" => positive,
                "Int" => positive ? 1 : 0,
                "Float" => positive ? 1.0 : 0.0,
                "Str" => "auto",
                _ when enums.TryGetValue(f.TypeName, out var vals) && vals.Count > 0 => positive ? vals[0] : vals[^1],
                _ => "auto"
            };
        }

        var baseline = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var f in task.ResponseFields)
            baseline[f.Name] = BaseValue(f, preferAuthorize);

        if (task.AuthorizesWhen is null || EvaluatesAuthorizesWhen(spec, task, baseline) == preferAuthorize)
            return baseline;

        // Try flipping individual Bool/enum/Int fields to find an assignment matching preferAuthorize.
        foreach (var f in task.ResponseFields)
        {
            IEnumerable<object> candidates = f.TypeName switch
            {
                "Bool" => [true, false],
                "Int" => [1, 0, -1, 100],
                "Float" => [1.0, 0.0, -1.0],
                _ when enums.TryGetValue(f.TypeName, out var vals) => vals.Cast<object>(),
                _ => []
            };
            foreach (var cand in candidates)
            {
                var trial = new Dictionary<string, object?>(baseline, StringComparer.Ordinal) { [f.Name] = cand };
                if (EvaluatesAuthorizesWhen(spec, task, trial) == preferAuthorize)
                    return trial;
            }
        }
        return baseline;
    }
}
