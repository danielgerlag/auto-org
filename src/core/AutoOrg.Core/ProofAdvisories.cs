using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Core;

/// <summary>An inclusive-exclusive SemVer range: affected when <c>Introduced</c> &lt;= version &lt; <c>Fixed</c> (or &lt;= <c>LastAffected</c>).</summary>
public sealed record ProofVersionRange
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Introduced { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fixed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastAffected { get; init; }
}

/// <summary>
/// A known soundness bug in a verifier build. A certificate is affected when its <c>verifier.tool</c> matches
/// <c>Tool</c> (default <c>aorg-verify</c>), its version is in one of <c>Versions</c> or its assembly hash is listed in
/// <c>AssemblySha256</c>, and (when <c>Features</c> is non-empty) it uses at least one listed feature. Features are
/// derived from the certificate itself: <c>engine:&lt;name&gt;</c> for each completed engine, <c>kind:&lt;kind&gt;</c> for each
/// property kind, and <c>scope:unbounded</c> when any result is unbounded.
/// </summary>
public sealed record ProofAdvisory(string Id, string Summary)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tool { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProofVersionRange>? Versions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AssemblySha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Features { get; init; }
}

/// <summary>
/// Verifier soundness advisories. Admission under StrictFormal rejects any certificate (signed or re-verified on load)
/// produced by an affected verifier build. Load from a pinned file or a DSSE envelope signed by an advisory key.
/// </summary>
public sealed record ProofAdvisoryList(string Schema, IReadOnlyList<ProofAdvisory> Advisories)
{
    public const string SchemaV1 = "https://auto-org.dev/proof-advisories/v1";
    public const string PayloadType = "application/vnd.aorg.proof-advisories+json";

    private static readonly JsonSerializerOptions Json = new(ProofSigning.JsonOptions) { WriteIndented = true };

    public static ProofAdvisoryList Parse(byte[] json)
    {
        ProofAdvisoryList? list;
        try { list = JsonSerializer.Deserialize<ProofAdvisoryList>(json, Json); }
        catch (JsonException ex) { throw new InvalidDataException($"Malformed proof advisory list: {ex.Message}"); }
        if (list is null || list.Schema != SchemaV1)
            throw new InvalidDataException($"Proof advisory list must have schema '{SchemaV1}'.");
        foreach (var a in list.Advisories ?? throw new InvalidDataException("Proof advisory list has no 'advisories' array."))
        {
            if (a is null || string.IsNullOrWhiteSpace(a.Id))
                throw new InvalidDataException("Every proof advisory needs an id.");
            if ((a.Versions?.Count ?? 0) == 0 && (a.AssemblySha256?.Count ?? 0) == 0)
                throw new InvalidDataException($"Advisory {a.Id} must name verifier versions or assembly hashes.");
            foreach (var r in a.Versions ?? [])
                foreach (var bound in new[] { r?.Introduced, r?.Fixed, r?.LastAffected })
                    if (r is null || bound is not null && !ProofVerifierVersion.TryParse(bound, out _))
                        throw new InvalidDataException($"Advisory {a.Id} has an invalid version range.");
            if ((a.AssemblySha256 ?? []).Any(h => h is null || h.Length != 64 || !h.All(Uri.IsHexDigit)))
                throw new InvalidDataException($"Advisory {a.Id} has an invalid assembly SHA-256.");
        }
        return list;
    }

    /// <summary>
    /// Loads <paramref name="path"/>: a DSSE envelope verified against <paramref name="advisoryKeys"/> (required when
    /// keys are given), otherwise a plain list whose SHA-256 must equal <paramref name="pinnedSha256"/> when set.
    /// </summary>
    public static ProofAdvisoryList Load(string path, IReadOnlyList<ProofVerificationKey>? advisoryKeys = null, string? pinnedSha256 = null)
    {
        var bytes = File.ReadAllBytes(path);
        DsseEnvelope? envelope = null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("payloadType", out _))
                envelope = doc.RootElement.Deserialize<DsseEnvelope>(ProofSigning.JsonOptions);
        }
        catch (JsonException ex) { throw new InvalidDataException($"Malformed proof advisory file '{path}': {ex.Message}"); }

        if (envelope is not null)
        {
            var payload = ProofSigning.VerifyEnvelope(envelope, PayloadType, advisoryKeys ?? [], out var error, out _)
                ?? throw new InvalidDataException($"Proof advisory envelope '{path}': {error}");
            return Parse(payload);
        }
        if (advisoryKeys is { Count: > 0 })
            throw new InvalidDataException($"Proof advisory file '{path}' must be a DSSE envelope signed by a trusted advisory key.");
        if (!string.IsNullOrWhiteSpace(pinnedSha256) &&
            !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), pinnedSha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            throw new InvalidDataException($"Proof advisory file '{path}' does not match the pinned SHA-256.");
        return Parse(bytes);
    }

    public DsseEnvelope Sign(ECDsa key) => ProofSigning.SignPayload(PayloadType, JsonSerializer.SerializeToUtf8Bytes(this, Json), key);

    /// <summary>Advisories that apply to <paramref name="certificate"/>.</summary>
    public IReadOnlyList<ProofAdvisory> Affecting(ProofCertificate certificate)
    {
        var verifier = certificate.Verifier;
        var tool = verifier?.Tool ?? "";
        var features = Features(certificate);
        var parsed = ProofVerifierVersion.TryParse(verifier?.Version, out var version);
        return Advisories.Where(a =>
        {
            if (!string.Equals(a.Tool ?? "aorg-verify", tool, StringComparison.Ordinal)) return false;
            if (a.Features is { Count: > 0 } wanted && !wanted.Any(features.Contains)) return false;
            // An unparseable version cannot be shown to be outside a range: fail closed.
            bool versionHit = a.Versions is { Count: > 0 } ranges && (!parsed || ranges.Any(r => Contains(r, version)));
            bool hashHit = verifier?.AssemblySha256 is { } sha &&
                (a.AssemblySha256 ?? []).Contains(sha.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
            return versionHit || hashHit;
        }).ToList();
    }

    public static IReadOnlySet<string> Features(ProofCertificate certificate)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in certificate.Engines ?? [])
            if (e is { Completed: true }) set.Add($"engine:{e.Name}");
        foreach (var p in certificate.Properties ?? [])
        {
            if (p is null) continue;
            set.Add($"kind:{p.Kind}");
            if (p.IsUnbounded) set.Add("scope:unbounded");
        }
        if (certificate.Evidence is not null) set.Add("evidence");
        return set;
    }

    private static bool Contains(ProofVersionRange r, ProofVerifierVersion v)
    {
        if (r.Introduced is { } i && ProofVerifierVersion.TryParse(i, out var lo) && v.CompareTo(lo) < 0) return false;
        if (r.Fixed is { } f && ProofVerifierVersion.TryParse(f, out var hi) && v.CompareTo(hi) >= 0) return false;
        if (r.LastAffected is { } l && ProofVerifierVersion.TryParse(l, out var last) && v.CompareTo(last) > 0) return false;
        return true;
    }
}
