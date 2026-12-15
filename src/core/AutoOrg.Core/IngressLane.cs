using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace AutoOrg.Core;

/// <summary>
/// Pure, runtime-independent lane derivation for the durable inbox (`docs/server.md`, "Durable ingress inbox").
/// A lane is the unit of FIFO serialization: at most one entry per lane is in flight. Lanes mirror the engine's own
/// serialization keys and are length-prefix encoded (<see cref="EncodeLengthPrefixed"/>) so key values that contain
/// delimiters cannot collide. Golden vectors: <c>tests/fixtures/ingress/lane-vectors.json</c>.
/// <list type="bullet">
/// <item>stateful actor: <c>LP("actor", target, CanonicalKey(payload[key_by]) ?? "__singleton__")</c></item>
/// <item>agent with <c>thread_by</c>: <c>LP("thread", target, CanonicalKey(payload[thread_by]) ?? correlationId)</c>
/// (a blank thread key also falls back to the correlation id)</item>
/// <item>stateless actor, agent without <c>thread_by</c>: <c>LP("free", envelopeId)</c>, its own lane</item>
/// </list>
/// </summary>
public static class IngressLane
{
    public const string Singleton = "__singleton__";
    public const string ActorKind = "actor";
    public const string ThreadKind = "thread";
    public const string FreeKind = "free";

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    /// <summary>Derives the lane for an envelope addressed to <paramref name="target"/>. Throws for a target the spec does not declare.</summary>
    public static string For(OrgSpec spec, string target, IReadOnlyDictionary<string, object?> payload, string envelopeId, string correlationId, int laneConcurrency = 1)
    {
        var actor = spec.Actors.FirstOrDefault(a => string.Equals(a.Name, target, StringComparison.Ordinal));
        if (actor is not null)
        {
            if (actor.IsStateless) return EncodeLengthPrefixed(FreeKind, envelopeId);
            var key = actor.KeyBy is not null && payload.TryGetValue(actor.KeyBy.Name, out var kv) ? CanonicalKey(kv) : null;
            if (laneConcurrency > 1 && (actor.IsReentrant || actor.Handlers.Any(h => h.IsReentrant)))
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(envelopeId));
                var slot = BinaryPrimitives.ReadUInt32BigEndian(hash) % (uint)laneConcurrency;
                return EncodeLengthPrefixed(ActorKind, target, key ?? Singleton, slot.ToString(CultureInfo.InvariantCulture));
            }
            return EncodeLengthPrefixed(ActorKind, target, key ?? Singleton);
        }

        var agent = spec.Agents.FirstOrDefault(a => string.Equals(a.Name, target, StringComparison.Ordinal));
        if (agent is not null)
        {
            if (string.IsNullOrWhiteSpace(agent.ThreadByField)) return EncodeLengthPrefixed(FreeKind, envelopeId);
            var thread = payload.TryGetValue(agent.ThreadByField, out var tv) ? CanonicalKey(tv) : null;
            return EncodeLengthPrefixed(ThreadKind, target, string.IsNullOrWhiteSpace(thread) ? correlationId : thread);
        }

        throw new ArgumentException($"Unknown actor or agent '{target}'.", nameof(target));
    }

    /// <summary>
    /// Canonical text of a payload key value, pinned across runtimes: strings as-is; integers in invariant decimal;
    /// booleans <c>true</c>/<c>false</c>; floating-point numbers in .NET round-trip (<c>"R"</c>) invariant form
    /// (shortest round-trip digits, integral values without a fraction, exponents as <c>E+XX</c>/<c>E-XX</c>);
    /// lists and maps as compact JSON. Returns null for null or a missing value.
    /// </summary>
    public static string? CanonicalKey(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToString(value, CultureInfo.InvariantCulture),
        float f => ((double)f).ToString("R", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        decimal m => ((double)m).ToString("R", CultureInfo.InvariantCulture),
        JsonElement je => CanonicalJsonElement(je),
        _ => JsonSerializer.Serialize(value, CompactJson)
    };

    private static string? CanonicalJsonElement(JsonElement je) => je.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => je.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => je.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture) : je.GetDouble().ToString("R", CultureInfo.InvariantCulture),
        _ => JsonSerializer.Serialize(je, CompactJson)
    };

    /// <summary>Length-prefixed encoding shared with the ingress HMAC canonical string: <c>{utf8ByteLength}:{value}</c> joined with <c>;</c>.</summary>
    public static string EncodeLengthPrefixed(params string[] fields)
        => string.Join(";", fields.Select(f => $"{Encoding.UTF8.GetByteCount(f)}:{f}"));

    /// <summary>The target named by an actor or thread lane, or null for a free lane.</summary>
    public static string? TargetOf(string laneKey)
    {
        var fields = DecodeLengthPrefixed(laneKey);
        return fields.Count >= 2 && fields[0] is ActorKind or ThreadKind ? fields[1] : null;
    }

    public static IReadOnlyList<string> DecodeLengthPrefixed(string encoded)
    {
        var fields = new List<string>();
        var bytes = Encoding.UTF8.GetBytes(encoded);
        int i = 0;
        while (i < bytes.Length)
        {
            int colon = Array.IndexOf(bytes, (byte)':', i);
            if (colon < 0 || !int.TryParse(Encoding.ASCII.GetString(bytes, i, colon - i), NumberStyles.None, CultureInfo.InvariantCulture, out var len)
                || colon + 1 + len > bytes.Length)
                throw new FormatException($"Malformed length-prefixed value '{encoded}'.");
            fields.Add(Encoding.UTF8.GetString(bytes, colon + 1, len));
            i = colon + 1 + len;
            if (i < bytes.Length)
            {
                if (bytes[i] != (byte)';') throw new FormatException($"Malformed length-prefixed value '{encoded}'.");
                i++;
            }
        }
        return fields;
    }
}
