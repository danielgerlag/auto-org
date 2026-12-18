using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Core;

/// <summary>
/// Immutable, content-addressed descriptor for a `.aorg` <c>File</c> value.
/// Carried in <see cref="OrgEnvelope"/> payloads, actor state, role tasks, and tool contracts
/// while raw bytes remain in an <c>IFileStore</c> (claim-check pattern).
/// </summary>
public sealed record OrgFile(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("media_type")] string MediaType,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("filename")] string? Filename = null)
{
    public static readonly IReadOnlySet<string> MemberNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "id", "sha256", "media_type", "filename", "size_bytes"
    };

    /// <summary>Canonical dictionary representation stored in envelopes and actor state so `.member` expressions work natively.</summary>
    public Dictionary<string, object?> ToDictionary() => new(StringComparer.Ordinal)
    {
        ["id"] = Id,
        ["sha256"] = Sha256,
        ["media_type"] = MediaType,
        ["filename"] = Filename ?? "",
        ["size_bytes"] = SizeBytes is >= int.MinValue and <= int.MaxValue ? (object)(int)SizeBytes : SizeBytes
    };

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string SanitizeFilename(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename)) return "";
        var leaf = Path.GetFileName(filename.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(leaf)) return "";
        var clean = new string(leaf.Where(c => !char.IsControl(c) && c is not '/' and not '\\' and not '"' and not ';').ToArray()).Trim();
        return clean.Length > 255 ? clean[..255] : clean;
    }

    public static string UnwrapOptionalType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return "";
        var t = typeName.Trim();
        while (true)
        {
            if (t.EndsWith('?'))
            {
                t = t[..^1].TrimEnd();
                continue;
            }
            if (t.Length > 8 && t.StartsWith("Option<", StringComparison.Ordinal) && t[^1] == '>')
            {
                t = t[7..^1].Trim();
                continue;
            }
            return t;
        }
    }

    public static bool IsOptionalType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return false;
        var t = typeName.Trim();
        return t.EndsWith('?') || (t.Length > 8 && t.StartsWith("Option<", StringComparison.Ordinal) && t[^1] == '>');
    }

    public static bool IsFileType(string? typeName)
        => string.Equals(UnwrapOptionalType(typeName), "File", StringComparison.Ordinal);

    public static bool IsFileListType(string? typeName)
    {
        var t = UnwrapOptionalType(typeName);
        if (t.Length <= 6 || !t.StartsWith("List<", StringComparison.Ordinal) || t[^1] != '>')
            return false;
        return IsFileType(t[5..^1]);
    }

    public static bool ContainsFileType(string? typeName)
        => IsFileType(typeName) || IsFileListType(typeName);

    public static bool HasFileFields(MsgDecl msg)
        => msg.Fields.Any(f => ContainsFileType(f.TypeName));

    public static bool TryFromObject(object? value, out OrgFile? file, out string? error)
    {
        file = null;
        error = null;
        if (value is null)
        {
            error = "File value cannot be null.";
            return false;
        }
        if (value is OrgFile existing)
            return Validate(existing, out file, out error);

        if (value is JsonElement je)
            value = OrgValueTypes.FromJson(je);

        IReadOnlyDictionary<string, object?>? dict = value switch
        {
            IReadOnlyDictionary<string, object?> ro => ro,
            IDictionary<string, object?> d => new Dictionary<string, object?>(d, StringComparer.Ordinal),
            _ => null
        };
        if (dict is null)
        {
            error = $"File must be an object with id, sha256, media_type, and size_bytes (got {value?.GetType().Name ?? "null"}).";
            return false;
        }

        if (!dict.TryGetValue("id", out var rawId) || rawId is not string id || string.IsNullOrWhiteSpace(id))
        {
            error = "File.id must be a non-empty string.";
            return false;
        }
        if (!dict.TryGetValue("sha256", out var rawSha) || rawSha is not string sha || string.IsNullOrWhiteSpace(sha))
        {
            error = "File.sha256 must be a non-empty string.";
            return false;
        }
        if (!dict.TryGetValue("media_type", out var rawMt) || rawMt is not string mediaType || string.IsNullOrWhiteSpace(mediaType))
        {
            error = "File.media_type must be a non-empty MIME type string.";
            return false;
        }
        if (!dict.TryGetValue("size_bytes", out var rawSize) || !TryToNonNegativeLong(rawSize, out var sizeBytes))
        {
            error = "File.size_bytes must be a non-negative integer.";
            return false;
        }

        string? filename = null;
        if (dict.TryGetValue("filename", out var rawName) && rawName is not null)
        {
            if (rawName is not string fn)
            {
                error = "File.filename must be a string when present.";
                return false;
            }
            filename = SanitizeFilename(fn);
        }

        return Validate(new OrgFile(id.Trim(), sha.Trim(), mediaType.Trim(), sizeBytes, filename ?? ""), out file, out error);
    }

    private static bool Validate(OrgFile candidate, out OrgFile? file, out string? error)
    {
        file = null;
        error = null;
        if (string.IsNullOrWhiteSpace(candidate.Id)
            || candidate.Id.Any(char.IsWhiteSpace)
            || candidate.Id.Contains('/', StringComparison.Ordinal)
            || candidate.Id.Contains('\\', StringComparison.Ordinal)
            || candidate.Id.Contains("..", StringComparison.Ordinal))
        {
            error = $"File.id '{candidate.Id}' is invalid.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(candidate.Sha256) || candidate.Sha256.Any(char.IsWhiteSpace))
        {
            error = $"File.sha256 '{candidate.Sha256}' is invalid.";
            return false;
        }
        var slash = candidate.MediaType.IndexOf('/');
        if (slash <= 0 || slash == candidate.MediaType.Length - 1 || candidate.MediaType.Any(char.IsWhiteSpace))
        {
            error = $"File.media_type '{candidate.MediaType}' must be a valid MIME type (e.g. 'application/pdf').";
            return false;
        }
        if (candidate.SizeBytes < 0)
        {
            error = $"File.size_bytes must be >= 0 (got {candidate.SizeBytes}).";
            return false;
        }
        file = candidate with { Filename = SanitizeFilename(candidate.Filename) };
        return true;
    }

    private static bool TryToNonNegativeLong(object? value, out long result)
    {
        result = 0;
        switch (value)
        {
            case int i when i >= 0: result = i; return true;
            case long l when l >= 0: result = l; return true;
            case double d when double.IsFinite(d) && d >= 0 && Math.Truncate(d) == d && d <= long.MaxValue:
                result = (long)d; return true;
            case decimal m when m >= 0 && decimal.Truncate(m) == m && m <= long.MaxValue:
                result = (long)m; return true;
            default:
                return false;
        }
    }

    public static IReadOnlyList<(string FieldName, OrgFile File)> ExtractFiles(
        IReadOnlyDictionary<string, object?> payload,
        IEnumerable<FieldDecl> fields)
    {
        var list = new List<(string, OrgFile)>();
        foreach (var f in fields)
        {
            if (!payload.TryGetValue(f.Name, out var v) || v is null) continue;
            if (IsFileType(f.TypeName))
            {
                if (TryFromObject(v, out var file, out _) && file is not null)
                    list.Add((f.Name, file));
            }
            else if (IsFileListType(f.TypeName) && v is System.Collections.IEnumerable seq and not string)
            {
                foreach (var item in seq)
                {
                    if (TryFromObject(item, out var file, out _) && file is not null)
                        list.Add((f.Name, file));
                }
            }
        }
        return list;
    }

    public static bool IsImageMediaType(string mediaType)
    {
        var baseType = NormalizeMediaType(mediaType);
        return baseType is "image/png" or "image/jpeg" or "image/gif" or "image/webp";
    }

    public static bool IsTextMediaType(string mediaType)
    {
        var baseType = NormalizeMediaType(mediaType);
        return baseType.StartsWith("text/", StringComparison.Ordinal)
               || baseType is "application/json" or "application/xml" or "application/javascript"
                   or "application/x-yaml" or "application/yaml" or "application/toml"
               || baseType.EndsWith("+json", StringComparison.Ordinal)
               || baseType.EndsWith("+xml", StringComparison.Ordinal);
    }

    public static string NormalizeMediaType(string mediaType)
    {
        var semi = mediaType.IndexOf(';');
        return (semi >= 0 ? mediaType[..semi] : mediaType).Trim().ToLowerInvariant();
    }

    /// <summary>Deterministic symbolic File descriptor used by bounded verifiers (BFS / TLC).</summary>
    public static Dictionary<string, object?> Synthetic(int index, string mediaType = "application/pdf", int sizeBytes = 1024)
        => new OrgFile($"F{index}", $"H{index}", mediaType, sizeBytes, $"file{index}.pdf").ToDictionary();
}
