using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Core;

public static class ProofTiers
{
    public const string DevBfs = "dev_bfs";
    public const string StrictFormal = "strict_formal";

    /// <summary>
    /// Admission outcome, never minted by the certifier: a `strict_formal` certificate whose every fuzz-validated
    /// unbounded proof (at least one) was independently re-derived from the IR and discharged by the loader.
    /// Bounded BFS results are still trusted via the signer or on-load re-verification.
    /// </summary>
    public const string CheckedFormal = "checked_formal";
}

public static class ProofPropertyResults
{
    public const string Proved = "proved";
    public const string Violated = "violated";
    public const string Skipped = "skipped";
    public const string Vacuous = "vacuous";
}

/// <summary>What a <see cref="ProofPropertyResult"/> claims: a proof within the declared bounds, or for all states.</summary>
public static class ProofScopes
{
    /// <summary>Proved for the bounded abstraction of a `verify` block (the default when <c>Scope</c> is null).</summary>
    public const string Bounded = "bounded";
    /// <summary>Proved without bounds (all keys, payload values, interleavings), e.g. by `aorg prove` induction.</summary>
    public const string Unbounded = "unbounded";
}

/// <summary>Identity of the verifier build that produced a certificate.</summary>
public sealed record ProofVerifierBuild(string Tool, string Version, string? AssemblySha256);

/// <summary>Effective bounded delivery and scheduling assumptions, with world inputs in declaration order.</summary>
public sealed record ProofModelAssumptions(string Delivery, string Fairness, IReadOnlyList<string> WorldInputs);

/// <summary>
/// The bounded abstraction one `verify` block was checked under: its declared bounds plus what the checker derived and
/// applied. <c>AutoDomains</c> is false in bounds-only mode (`AutoDomains: {false}`); <c>DerivedDomains</c> are the value
/// domains actually explored; <c>Reductions</c> are the (verdict-preserving) state-space reductions applied; and
/// <c>LimitsHit</c> are scope limits the exploration reached (behaviour beyond them is outside the abstraction).
/// </summary>
public sealed record ProofBoundsRecord(
    string Verify,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Bounds,
    IReadOnlyList<string> ExternalEmits,
    IReadOnlyList<string> Invariants,
    IReadOnlyList<string> Temporals,
    bool AutoDomains = true,
    IReadOnlyDictionary<string, string>? DerivedDomains = null,
    IReadOnlyList<string>? Reductions = null,
    IReadOnlyList<string>? LimitsHit = null,
    IReadOnlyDictionary<string, int>? ActorKeyCounts = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Responses { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Precedences { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? EffectiveLimits { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProofModelAssumptions? Assumptions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, int>? EffectTriggers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnprotectedOperations { get; init; }
    /// <summary>
    /// Values `--refine-domains` added to the derived domains (bound name → values), already reflected in
    /// <c>DerivedDomains</c>. Adding them to the block's `bounds` reproduces the explored abstraction.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? RefinedBounds { get; init; }

    /// <summary>
    /// Domain approximation notes produced while deriving value domains (for example arithmetic accumulation or
    /// capped string/collection sizes). Informational transparency evidence; omitted when none were reported.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DomainApproximations { get; init; }
}

/// <summary>
/// One verification engine run that contributed to a certificate. <c>FuzzValidatedFragment</c> applies to unbounded
/// engines (`induction`): true when every obligation it proved lies in the fragment its differential fuzzer covers.
/// </summary>
public sealed record ProofEngineRun(
    string Name,
    bool Required,
    bool Completed,
    bool Passed,
    bool Exhaustive,
    int StatesExplored,
    int TransitionsExplored,
    int DecisionsChecked,
    int DecisionsSkipped,
    string Detail,
    bool? FuzzValidatedFragment = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? BoundedOnly { get; init; }
}

public sealed record ProofCoverage(
    int VerifyBlocks,
    int PropertiesChecked,
    int PropertiesProved,
    int ExploredStates,
    int TransitionsExplored,
    int DecisionsTotal,
    int DecisionsProved,
    int DecisionsSkipped,
    bool Truncated,
    IReadOnlyList<string> VacuousProperties,
    IReadOnlyList<string> UnreachableHandlers);

/// <summary>Test strength over generated implementation mutations, not a mathematical proof.</summary>
public sealed record MutationEvidence(bool Complete, bool FullScope, int Total, int Killed, int Survived,
    int Inconclusive, int Unsupported, double? Score);

/// <summary>
/// One property result. <c>Scope</c> is <see cref="ProofScopes.Bounded"/> (null) or <see cref="ProofScopes.Unbounded"/>.
/// <c>FuzzValidated</c> is set on unbounded results: whether the obligation lies in the fragment the prover's differential
/// fuzzer covers. Only fuzz-validated unbounded proofs count toward `strict_formal`; others are recorded evidence.
/// </summary>
public sealed record ProofPropertyResult(
    string Verify,
    string Name,
    string Kind,
    string Result,
    string Engine,
    string? Scope = null,
    bool? FuzzValidated = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InductionStatus { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    /// <summary>Truth of the entire bounded `eventually` goal at step zero. Absent on legacy evidence and non-temporals.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HoldsInitially { get; init; }

    /// <summary>Distinct actor keys (response) or matching emission tuples (precedence) that triggered this claim.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TriggerCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResponseRanking? Ranking { get; init; }

    /// <summary>Unbounded results: per-spec kernel-vs-encoding sampling evidence (an additional basis, not a proof).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TranslationValidationEvidence? TranslationValidation { get; init; }

    public bool IsUnbounded => string.Equals(Scope, ProofScopes.Unbounded, StringComparison.Ordinal);

    internal bool IsBoundedClaim => !IsUnbounded && Kind is "invariant" or "temporal" or "effect" or "response" or "precedence";

    /// <summary>An unbounded proof that counts toward `strict_formal`: proved, and inside the fuzz-validated fragment.</summary>
    public bool IsValidatedUnboundedProof =>
        Kind is not ("ranked_response" or "conservation" or "key_invariant") && IsUnbounded && FuzzValidated == true && string.Equals(Result, ProofPropertyResults.Proved, StringComparison.Ordinal);
}

/// <summary>
/// A proof certificate binds a verification result to the exact bundle it was computed for: the contract and law hashes,
/// a canonical hash of the whole IR, and a canonical hash of the bounded abstraction (`verify` blocks). It records the
/// engines that ran, their coverage, and per-property results. `strict_formal` is only valid when
/// <see cref="StrictFormalBlockers"/> is empty; runtimes re-evaluate that rule from the certificate fields.
/// </summary>
public sealed record ProofCertificate(
    string Schema,
    string OrgName,
    string OrgVersion,
    string ContractSha256,
    string LawSha256,
    string IrSha256,
    string AbstractionSha256,
    string Tier,
    string Engine,
    bool Exhaustive,
    bool Passed,
    ProofVerifierBuild Verifier,
    IReadOnlyList<ProofBoundsRecord> Bounds,
    ProofCoverage Coverage,
    IReadOnlyList<ProofPropertyResult> Properties,
    IReadOnlyList<ProofEngineRun> Engines,
    string IssuedAt)
{
    public const string SchemaV1 = "https://auto-org.dev/proof-certificate/v1";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MutationEvidence? Mutation { get; init; }

    /// <summary>
    /// Checkable evidence for unbounded results (see <see cref="ProofEvidence"/>). Optional and never consulted by
    /// <see cref="StrictFormalBlockers"/>; a loader-side checker uses it to establish <see cref="ProofTiers.CheckedFormal"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProofEvidence? Evidence { get; init; }

    /// <summary>Golden kernel conformance vectors computed by the verifier's kernel for this IR (runtime binding).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProofRuntimeBinding? Runtime { get; init; }

    internal bool HasDuplicatePropertyResults()
    {
        var seen = new HashSet<(string Verify, string Name, string Kind, string Engine)>();
        return (Properties ?? []).Any(p => p is not null && !seen.Add((p.Verify, p.Name, p.Kind, p.Engine)));
    }

    /// <summary>Reasons this certificate cannot support `strict_formal`, ignoring its own tier claim.</summary>
    public IReadOnlyList<string> StrictFormalBlockers()
    {
        var b = new List<string>();
        if (!string.Equals(Schema, SchemaV1, StringComparison.Ordinal)) b.Add($"unsupported certificate schema '{Schema}'");
        if (!Passed) b.Add("verification did not pass");
        if (Engines?.Any(e => e is null) == true)
        {
            b.Add("malformed engine record");
            return b;
        }
        if (!Exhaustive || !(Engines ?? []).Any(e => e.Completed && e.Passed && e.Exhaustive))
            b.Add("no exhaustive engine covered every verify block");
        if (Coverage is null)
        {
            b.Add("certificate has no coverage record");
            return b;
        }
        if (Coverage.VerifyBlocks <= 0 || Coverage.PropertiesChecked <= 0)
            b.Add("vacuous proof: no invariant, temporal or effect property was checked");
        if (Coverage.Truncated) b.Add("state-space exploration was truncated");
        if (Coverage.DecisionsSkipped > 0) b.Add($"{Coverage.DecisionsSkipped} decision table(s) lack a universal proof (skipped)");
        if (Coverage.DecisionsSkipped < 0 || Coverage.DecisionsProved < 0 ||
            Coverage.DecisionsTotal != (long)Coverage.DecisionsProved + Coverage.DecisionsSkipped)
            b.Add("inconsistent decision coverage; rebuild the certificate");
        var props = Properties ?? [];
        if (props.Any(p => p is null) || (Bounds ?? []).Any(r => r is null || r.DomainApproximations?.Any(n => n is null) == true))
        {
            b.Add("malformed property results or bounds");
            return b;
        }
        if (HasDuplicatePropertyResults())
            b.Add("duplicate property results; rebuild the certificate");
        if (props.Any(p => p.Kind == "conservation"))
            b.Add("conservation proofs are outside the fuzz-validated fragment");
        if (props.Any(p => p.Kind == "key_invariant"))
            b.Add("same-key relational invariants have no bounded evidence and are outside the fuzz-validated fragment");
        // Induction can discharge an invariant, never a same-named progress obligation.
        var unboundedProofs = props.Where(p => p.Kind == "inductive_invariant" && p.Engine == "induction" && p.IsValidatedUnboundedProof)
            .Select(p => $"{p.Verify}.{p.Name}").ToHashSet(StringComparer.Ordinal);
        foreach (var t in props.Where(p => !p.IsUnbounded && p.Kind == "temporal"))
        {
            if (t.HoldsInitially == true)
                b.Add($"{t.Verify}.{t.Name}: `eventually` already holds in the initial state; use a goal that starts false to check progress");
            else if (t.HoldsInitially is null)
                b.Add($"{t.Verify}.{t.Name}: missing initial-state temporal evidence; rebuild the certificate");
        }
        var monitors = props.Where(p => p.Kind is "response" or "precedence").ToList();
        foreach (var p in props.Where(p => p.Kind == "ranked_response"))
        {
            if (!p.IsUnbounded || p.Engine != "induction" || p.FuzzValidated == true ||
                p.Result is not (ProofPropertyResults.Proved or ProofPropertyResults.Skipped) ||
                p.Result == ProofPropertyResults.Proved && p.FuzzValidated != false ||
                p.Ranking is not { Field.Length: > 0, FairDelivery.Length: > 0 } ||
                !(Engines ?? []).Any(e => e is { Name: "induction", Completed: true, Passed: true }) ||
                !monitors.Any(m => m.Kind == "response" && m.Verify == p.Verify && m.Name == p.Name))
                b.Add($"{p.Verify}.{p.Name}: invalid ranked response evidence");
        }
        foreach (var p in monitors)
        {
            var name = $"{p.Verify}.{p.Name}";
            unboundedProofs.Remove(name);
            if (p.Scope is not (null or ProofScopes.Bounded) || p.Engine != "bfs")
                b.Add($"{name}: {p.Kind} requires bounded BFS evidence");
            if (p.TriggerCount is null)
                b.Add($"{name}: missing trigger count for {p.Kind}; rebuild the certificate");
            else if (p.TriggerCount <= 0)
                b.Add($"{name}: vacuous {p.Kind}; trigger count must be positive");
        }
        if ((Engines ?? []).Where(e => e.Name == "bfs").ToArray() is not
            [{ Completed: true, Passed: true, Exhaustive: true } bfs] ||
            bfs.StatesExplored != Coverage.ExploredStates || bfs.TransitionsExplored != Coverage.TransitionsExplored ||
            Coverage.ExploredStates < 0 || Coverage.TransitionsExplored < 0)
            b.Add("missing or inconsistent exhaustive BFS coverage; rebuild the certificate");
        var declared = (Bounds ?? []).SelectMany(r =>
            (r.Responses ?? []).Select(name => (r.Verify, Kind: "response", Name: name))
                .Concat((r.Precedences ?? []).Select(name => (r.Verify, Kind: "precedence", Name: name)))).ToList();
        if (declared.Count != monitors.Count || declared.DistinctBy(c => (c.Verify, c.Name)).Count() != declared.Count
            || !declared.ToHashSet().SetEquals(monitors.Select(p => (p.Verify, p.Kind, p.Name))))
            b.Add("bounded response and precedence results do not match the claims in the certificate bounds");
        var vac = (Coverage.VacuousProperties ?? []).Where(v => !unboundedProofs.Contains(v)).ToList();
        if (vac.Count > 0) b.Add($"vacuous properties: {string.Join(", ", vac)}");
        var notProved = props.Where(p => p.IsUnbounded
                ? string.Equals(p.Result, ProofPropertyResults.Violated, StringComparison.Ordinal)
                : !string.Equals(p.Result, ProofPropertyResults.Proved, StringComparison.Ordinal)
                  && !(p.Kind == "invariant" && string.Equals(p.Result, ProofPropertyResults.Vacuous, StringComparison.Ordinal) && unboundedProofs.Contains($"{p.Verify}.{p.Name}")))
            .ToList();
        if (notProved.Count > 0) b.Add($"properties not proved: {string.Join(", ", notProved.Select(p => string.IsNullOrEmpty(p.Verify)
            ? $"{p.Name}={p.Result}" : $"{p.Verify}.{p.Name}={p.Result}"))}");
        var bounded = props.Where(p => p.IsBoundedClaim).ToList();
        if (bounded.Any(p => p.Engine != "bfs" || p.Scope is not (null or ProofScopes.Bounded)) ||
            props.Any(p => !p.IsUnbounded && !p.IsBoundedClaim && p.Kind != "decision"))
            b.Add("bounded claims require bounded BFS evidence");
        if (bounded.Count != Coverage.PropertiesChecked ||
            bounded.Count(p => p.Result == ProofPropertyResults.Proved) != Coverage.PropertiesProved)
            b.Add("property results do not account for every checked property");
        if (Coverage.VacuousProperties is null || !Coverage.VacuousProperties.Order(StringComparer.Ordinal).SequenceEqual(
            bounded.Where(p => p.Result == ProofPropertyResults.Vacuous).Select(p => $"{p.Verify}.{p.Name}").Order(StringComparer.Ordinal)))
            b.Add("inconsistent vacuity evidence; rebuild the certificate");
        var decisions = props.Where(p => p.Kind == "decision").ToList();
        if (decisions.Any(p => p.Verify != "" || p.Engine != "decision-interval" || p.Scope is not null) ||
            decisions.Count(p => p.Name?.EndsWith(".UniversalCompleteness", StringComparison.Ordinal) == true) != Coverage.DecisionsTotal)
            b.Add("missing or inconsistent universal decision results; rebuild the certificate");
        var interval = (Engines ?? []).Where(e => e.Name == "decision-interval").ToArray();
        if ((Coverage.DecisionsTotal > 0 || interval.Length > 0) &&
            (interval is not [{ Completed: true, Passed: true } run] || run.DecisionsChecked != Coverage.DecisionsProved ||
             run.DecisionsSkipped != Coverage.DecisionsSkipped))
            b.Add("missing or inconsistent decision-interval coverage; rebuild the certificate");
        foreach (var e in Engines ?? [])
        {
            if (e.Required && !e.Completed) b.Add($"requested engine '{e.Name}' did not run ({e.Detail})");
            if (e.Completed && !e.Passed) b.Add($"engine '{e.Name}' failed");
            if (e.DecisionsSkipped > 0) b.Add($"engine '{e.Name}' skipped {e.DecisionsSkipped} decision table(s)");
            if (e.DecisionsSkipped < 0 || e.Name == "z3" && e.Completed && e.DecisionsChecked != Coverage.DecisionsTotal)
                b.Add($"engine '{e.Name}' has inconsistent decision counts");
        }
        return b.Distinct(StringComparer.Ordinal).ToList();
    }

    public static string ClassifyTier(IReadOnlyList<string> blockers) => blockers.Count == 0 ? ProofTiers.StrictFormal : ProofTiers.DevBfs;
}

public sealed record DsseSignature(string Keyid, string Sig);

/// <summary>DSSE envelope (https://github.com/secure-systems-lab/dsse) carrying an in-toto Statement v1.</summary>
public sealed record DsseEnvelope(string PayloadType, string Payload, IReadOnlyList<DsseSignature> Signatures);

/// <summary>A trusted ECDSA P-256 verification key.</summary>
public sealed class ProofVerificationKey
{
    private const string P256Oid = "1.2.840.10045.3.1.7";

    private ProofVerificationKey(ECDsa key, string keyId)
    {
        Key = key;
        KeyId = keyId;
    }

    public ECDsa Key { get; }
    public string KeyId { get; }

    public static ProofVerificationKey FromPem(string pem)
    {
        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pem);
        var p = ecdsa.ExportParameters(false);
        if (!string.Equals(p.Curve.Oid?.Value, P256Oid, StringComparison.Ordinal) && !string.Equals(p.Curve.Oid?.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Proof signing keys must be ECDSA P-256.");
        var pub = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = p.Q });
        return new ProofVerificationKey(pub, ProofSigning.KeyId(pub));
    }

    public static ProofVerificationKey FromFile(string path) => FromPem(File.ReadAllText(path));
}

/// <summary>SemVer 2.0.0 comparator for proof verifier versions (<c>major.minor.patch[-prerelease][+build]</c>).</summary>
public readonly record struct ProofVerifierVersion(int Major, int Minor, int Patch, IReadOnlyList<string> Prerelease)
    : IComparable<ProofVerifierVersion>
{
    public static bool TryParse(string? raw, out ProofVerifierVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];

        var plus = s.IndexOf('+');
        if (plus >= 0)
        {
            var build = s[(plus + 1)..];
            s = s[..plus];
            if (string.IsNullOrEmpty(build)) return false;
            foreach (var ident in build.Split('.'))
                if (!IsValidSemVerIdent(ident)) return false;
        }

        string? pre = null;
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
            if (string.IsNullOrEmpty(pre)) return false;
        }

        var parts = s.Split('.');
        if (parts.Length != 3) return false;
        if (!TryParseSemVerCoreInt(parts[0], out var major)
            || !TryParseSemVerCoreInt(parts[1], out var minor)
            || !TryParseSemVerCoreInt(parts[2], out var patch))
            return false;

        string[] preParts = [];
        if (pre is not null)
        {
            preParts = pre.Split('.');
            foreach (var ident in preParts)
            {
                if (!IsValidSemVerIdent(ident)) return false;
                if (IsAllAsciiDigits(ident) && ident.Length > 1 && ident[0] == '0') return false;
            }
        }

        version = new ProofVerifierVersion(major, minor, patch, preParts);
        return true;
    }

    public int CompareTo(ProofVerifierVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        bool aHasPre = Prerelease.Count > 0, bHasPre = other.Prerelease.Count > 0;
        if (!aHasPre && !bHasPre) return 0;
        if (!aHasPre) return 1;
        if (!bHasPre) return -1;

        var len = Math.Min(Prerelease.Count, other.Prerelease.Count);
        for (int i = 0; i < len; i++)
        {
            var a = Prerelease[i];
            var b = other.Prerelease[i];
            bool aNum = IsAllAsciiDigits(a);
            bool bNum = IsAllAsciiDigits(b);
            c = (aNum, bNum) switch
            {
                // Numeric prerelease identifiers have no leading zeros, so length-then-ordinal is exact arbitrary-precision order.
                (true, true) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a, b)
            };
            if (c != 0) return c;
        }
        return Prerelease.Count.CompareTo(other.Prerelease.Count);
    }

    private static bool TryParseSemVerCoreInt(string s, out int value)
    {
        value = 0;
        if (!IsAllAsciiDigits(s) || (s.Length > 1 && s[0] == '0')) return false;
        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsAllAsciiDigits(string s)
    {
        if (s.Length == 0) return false;
        foreach (var ch in s)
            if (ch is < '0' or > '9') return false;
        return true;
    }

    private static bool IsValidSemVerIdent(string s)
    {
        if (s.Length == 0) return false;
        foreach (var ch in s)
            if (ch is not ((>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-'))
                return false;
        return true;
    }
}

/// <summary>Runtime trust settings for <see cref="ProofPolicy.StrictFormal"/>.</summary>
public sealed record ProofTrustOptions
{
    public const string TrustedKeysEnvVar = "AORG_PROOF_TRUSTED_KEYS";
    public const string MinVerifierVersionEnvVar = "AORG_PROOF_MIN_VERIFIER_VERSION";

    /// <summary>Keys whose DSSE signatures over a proof certificate are accepted.</summary>
    public IReadOnlyList<ProofVerificationKey> TrustedKeys { get; init; } = [];

    /// <summary>
    /// Optional local verifier (for example <c>AutoOrg.Verify.ProofCertifier.Reverify</c>) that re-derives a certificate
    /// from the spec on load. Accepted when it reports zero strict-formal blockers.
    /// </summary>
    public Func<OrgSpec, ProofCertificate>? Reverifier { get; init; }

    /// <summary>
    /// Optional minimum SemVer version required for <c>certificate.verifier.version</c> under
    /// <see cref="ProofPolicy.StrictFormal"/> (env <c>AORG_PROOF_MIN_VERIFIER_VERSION</c>). Certificates produced by an
    /// older verifier are rejected.
    /// </summary>
    public string? MinVerifierVersion { get; init; }

    public const string RequireCheckedEnvVar = "AORG_PROOF_REQUIRE_CHECKED";
    public const string AdvisoriesEnvVar = "AORG_PROOF_ADVISORIES";
    public const string AdvisoryKeysEnvVar = "AORG_PROOF_ADVISORY_KEYS";
    public const string AdvisoriesSha256EnvVar = "AORG_PROOF_ADVISORIES_SHA256";
    public const string TransparencyLogKeysEnvVar = "AORG_PROOF_TLOG_KEYS";
    public const string RequireTransparencyEnvVar = "AORG_PROOF_REQUIRE_TLOG";
    public const string RequireRuntimeConformanceEnvVar = "AORG_PROOF_REQUIRE_RUNTIME_CONFORMANCE";

    /// <summary>
    /// Optional loader-side checker for <see cref="ProofCertificate.Evidence"/> (for example
    /// <c>AutoOrg.Verify.ProofCertifier.CheckEvidence</c>). It must re-derive every query from the spec, never from the
    /// certificate. Its verdicts are reported in <see cref="AcceptedProof.Admission"/>.
    /// </summary>
    public Func<OrgSpec, ProofCertificate, IReadOnlyList<ProofEvidenceCheck>>? EvidenceChecker { get; init; }

    /// <summary>
    /// Require <see cref="ProofTiers.CheckedFormal"/>: an <see cref="EvidenceChecker"/> must confirm every fuzz-validated
    /// unbounded proof (at least one) in the accepted certificate (env <c>AORG_PROOF_REQUIRE_CHECKED</c>).
    /// </summary>
    public bool RequireCheckedEvidence { get; init; }

    /// <summary>Verifier soundness advisories; certificates from affected builds are rejected (env <c>AORG_PROOF_ADVISORIES</c>).</summary>
    public ProofAdvisoryList? Advisories { get; init; }

    /// <summary>Trusted transparency-log keys (env <c>AORG_PROOF_TLOG_KEYS</c>). When set, a present log entry must verify.</summary>
    public IReadOnlyList<ProofVerificationKey> TransparencyLogKeys { get; init; } = [];

    /// <summary>Accept a signature only with a verified transparency-log entry (env <c>AORG_PROOF_REQUIRE_TLOG</c>).</summary>
    public bool RequireTransparency { get; init; }

    /// <summary>
    /// Require the executing kernel to reproduce the certificate's golden conformance vectors
    /// (env <c>AORG_PROOF_REQUIRE_RUNTIME_CONFORMANCE</c>).
    /// </summary>
    public bool RequireRuntimeConformance { get; init; }

    public static ProofTrustOptions None { get; } = new();

    /// <summary>
    /// Loads trusted keys from <c>AORG_PROOF_TRUSTED_KEYS</c> (PEM files or directories, path-separator delimited),
    /// optional minimum verifier version from <c>AORG_PROOF_MIN_VERIFIER_VERSION</c>, and the evidence, advisory,
    /// transparency and runtime-conformance settings from their environment variables.
    /// </summary>
    public static ProofTrustOptions FromEnvironment() => FromEnvironment(includeTrustedKeys: true);

    /// <summary>As <see cref="FromEnvironment()"/>; with <paramref name="includeTrustedKeys"/> false, ignores <c>AORG_PROOF_TRUSTED_KEYS</c>.</summary>
    public static ProofTrustOptions FromEnvironment(bool includeTrustedKeys)
    {
        var rawKeys = includeTrustedKeys ? Environment.GetEnvironmentVariable(TrustedKeysEnvVar) : null;
        var minVer = Environment.GetEnvironmentVariable(MinVerifierVersionEnvVar);
        var advisories = Environment.GetEnvironmentVariable(AdvisoriesEnvVar);
        var advisoryKeys = Environment.GetEnvironmentVariable(AdvisoryKeysEnvVar);
        var tlogKeys = Environment.GetEnvironmentVariable(TransparencyLogKeysEnvVar);
        var trust = new ProofTrustOptions
        {
            TrustedKeys = string.IsNullOrWhiteSpace(rawKeys) ? [] : LoadKeys(SplitPathList(rawKeys)),
            MinVerifierVersion = string.IsNullOrWhiteSpace(minVer) ? null : minVer.Trim(),
            RequireCheckedEvidence = EnvFlag(RequireCheckedEnvVar),
            Advisories = string.IsNullOrWhiteSpace(advisories) ? null : ProofAdvisoryList.Load(advisories.Trim(),
                string.IsNullOrWhiteSpace(advisoryKeys) ? null : LoadKeys(SplitPathList(advisoryKeys)),
                Environment.GetEnvironmentVariable(AdvisoriesSha256EnvVar)),
            TransparencyLogKeys = string.IsNullOrWhiteSpace(tlogKeys) ? [] : LoadKeys(SplitPathList(tlogKeys)),
            RequireTransparency = EnvFlag(RequireTransparencyEnvVar),
            RequireRuntimeConformance = EnvFlag(RequireRuntimeConformanceEnvVar)
        };
        bool configured = trust.TrustedKeys.Count > 0 || trust.MinVerifierVersion is not null || trust.RequireCheckedEvidence ||
            trust.Advisories is not null || trust.TransparencyLogKeys.Count > 0 || trust.RequireTransparency || trust.RequireRuntimeConformance;
        return configured ? trust : None;
    }

    private static bool EnvFlag(string name) => Environment.GetEnvironmentVariable(name)?.Trim().ToLowerInvariant() is "1" or "true" or "yes";

    public static IReadOnlyList<string> SplitPathList(string raw)
        => raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IReadOnlyList<ProofVerificationKey> LoadKeys(IEnumerable<string> pathsOrDirectories)
    {
        var keys = new List<ProofVerificationKey>();
        foreach (var path in pathsOrDirectories)
        {
            if (Directory.Exists(path))
            {
                foreach (var f in Directory.GetFiles(path, "*.pem").OrderBy(x => x, StringComparer.Ordinal))
                    keys.Add(ProofVerificationKey.FromFile(f));
            }
            else if (File.Exists(path))
            {
                keys.Add(ProofVerificationKey.FromFile(path));
            }
            else
            {
                throw new FileNotFoundException($"Trusted proof key '{path}' was not found.", path);
            }
        }
        return keys;
    }
}

/// <summary>DSSE + in-toto signing and verification of <see cref="ProofCertificate"/>s with ECDSA P-256 / SHA-256.</summary>
public static class ProofSigning
{
    public const string PayloadType = "application/vnd.in-toto+json";
    public const string StatementType = "https://in-toto.io/Statement/v1";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private sealed record InTotoSubject(string Name, IReadOnlyDictionary<string, string> Digest);

    private sealed record InTotoStatement(
        [property: JsonPropertyName("_type")] string Type,
        IReadOnlyList<InTotoSubject> Subject,
        string PredicateType,
        ProofCertificate Predicate);

    public static string KeyId(ECDsa key) => Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();

    /// <summary>DSSE v1 pre-authentication encoding.</summary>
    public static byte[] Pae(string payloadType, byte[] payload)
    {
        var typeBytes = Encoding.UTF8.GetBytes(payloadType);
        var header = Encoding.UTF8.GetBytes($"DSSEv1 {typeBytes.Length} {payloadType} {payload.Length} ");
        var buf = new byte[header.Length + payload.Length];
        header.CopyTo(buf, 0);
        payload.CopyTo(buf, header.Length);
        return buf;
    }

    public static DsseEnvelope Sign(ProofCertificate certificate, ECDsa privateKey)
    {
        var subject = $"{certificate.OrgName}@{certificate.OrgVersion}";
        var statement = new InTotoStatement(
            StatementType,
            [
                new InTotoSubject($"{subject}/ir", new Dictionary<string, string> { ["sha256"] = certificate.IrSha256 }),
                new InTotoSubject($"{subject}/contract", new Dictionary<string, string> { ["sha256"] = certificate.ContractSha256 }),
                new InTotoSubject($"{subject}/law", new Dictionary<string, string> { ["sha256"] = certificate.LawSha256 })
            ],
            ProofCertificate.SchemaV1,
            certificate);
        var payload = JsonSerializer.SerializeToUtf8Bytes(statement, JsonOptions);
        return SignPayload(PayloadType, payload, privateKey);
    }

    /// <summary>
    /// Verifies that at least one envelope signature was made by a trusted key and returns the signed certificate.
    /// Nothing outside the signed payload is trusted.
    /// </summary>
    public static ProofCertificate? TryOpen(DsseEnvelope? envelope, IReadOnlyList<ProofVerificationKey> trustedKeys, out string error)
        => TryOpen(envelope, trustedKeys, out error, out _);

    internal static ProofCertificate? TryOpen(DsseEnvelope? envelope, IReadOnlyList<ProofVerificationKey> trustedKeys, out string error, out string keyId)
    {
        var payload = VerifyEnvelope(envelope, PayloadType, trustedKeys, out error, out keyId);
        if (payload is null) return null;

        try
        {
            var statement = JsonSerializer.Deserialize<InTotoStatement>(payload, JsonOptions);
            if (statement is null || !string.Equals(statement.Type, StatementType, StringComparison.Ordinal))
            {
                error = "signed payload is not an in-toto Statement v1";
                return null;
            }
            if (!string.Equals(statement.PredicateType, ProofCertificate.SchemaV1, StringComparison.Ordinal) || statement.Predicate is null)
            {
                error = $"signed predicateType '{statement.PredicateType}' is not {ProofCertificate.SchemaV1}";
                return null;
            }
            return statement.Predicate;
        }
        catch (JsonException ex)
        {
            error = $"signed payload is malformed: {ex.Message}";
            return null;
        }
    }

    /// <summary>DSSE-signs arbitrary <paramref name="payload"/> bytes of <paramref name="payloadType"/>.</summary>
    public static DsseEnvelope SignPayload(string payloadType, byte[] payload, ECDsa privateKey)
    {
        var sig = privateKey.SignData(Pae(payloadType, payload), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new DsseEnvelope(payloadType, Convert.ToBase64String(payload), [new DsseSignature(KeyId(privateKey), Convert.ToBase64String(sig))]);
    }

    /// <summary>
    /// Verifies that a trusted key signed <paramref name="envelope"/> with <paramref name="payloadType"/> and returns
    /// the signed payload bytes, or null with <paramref name="error"/>.
    /// </summary>
    public static byte[]? VerifyEnvelope(DsseEnvelope? envelope, string payloadType, IReadOnlyList<ProofVerificationKey> trustedKeys,
        out string error, out string keyId)
    {
        keyId = "";
        error = "";
        if (envelope is null) { error = "attestation carries no signed certificate envelope"; return null; }
        if (trustedKeys.Count == 0) { error = "no trusted proof keys are configured"; return null; }
        if (!string.Equals(envelope.PayloadType, payloadType, StringComparison.Ordinal))
        {
            error = $"unexpected DSSE payloadType '{envelope.PayloadType}'";
            return null;
        }

        byte[] payload;
        try { payload = Convert.FromBase64String(envelope.Payload ?? ""); }
        catch (FormatException) { error = "DSSE payload is not valid base64"; return null; }

        var pae = Pae(envelope.PayloadType, payload);
        foreach (var s in envelope.Signatures ?? [])
        {
            if (s is null) continue;
            byte[] sig;
            try { sig = Convert.FromBase64String(s.Sig ?? ""); }
            catch (FormatException) { continue; }
            foreach (var k in trustedKeys)
            {
                if (!string.IsNullOrEmpty(s.Keyid) && !string.Equals(s.Keyid, k.KeyId, StringComparison.Ordinal)) continue;
                if (k.Key.VerifyData(pae, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                {
                    keyId = k.KeyId;
                    return payload;
                }
            }
        }
        error = "no DSSE signature verifies against a trusted proof key";
        return null;
    }

    public static ECDsa LoadPrivateKeyPem(string pem)
    {
        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pem);
        if (ecdsa.KeySize != 256)
            throw new CryptographicException("Proof signing keys must be ECDSA P-256.");
        return ecdsa;
    }

    public static (string PrivateKeyPem, string PublicKeyPem, string KeyId) GenerateKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ecdsa.ExportPkcs8PrivateKeyPem(), ecdsa.ExportSubjectPublicKeyInfoPem(), KeyId(ecdsa));
    }
}

/// <summary>
/// Deterministic JSON canonicalization used for the law, IR, and abstraction digests. Mirrors
/// <c>autoorg_core.proof.canonical_json</c>: object keys sorted by UTF-16 code units, duplicate keys rejected, minimal
/// string escaping, integer literals as plain integers, and every other number (including whole-number floats such as
/// <c>2.0</c>, which runtimes read as Floats) as <c>&lt;digits&gt;e&lt;exponent&gt;</c> using the shortest round-trip digits.
/// </summary>
public static class CanonicalJson
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string Sha256(JsonElement element)
        => Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(Serialize(element)))).ToLowerInvariant();

    public static string Serialize(JsonElement element)
    {
        var sb = new StringBuilder();
        Write(sb, element);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var props = new List<JsonProperty>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject())
                {
                    if (!seen.Add(p.Name)) throw new FormatException($"Duplicate JSON key '{p.Name}' is not allowed in a proof-bound document.");
                    props.Add(p);
                }
                props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                sb.Append('{');
                for (int i = 0; i < props.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteString(sb, props[i].Name);
                    sb.Append(':');
                    Write(sb, props[i].Value);
                }
                sb.Append('}');
                break;
            }
            case JsonValueKind.Array:
            {
                sb.Append('[');
                int i = 0;
                foreach (var item in e.EnumerateArray())
                {
                    if (i++ > 0) sb.Append(',');
                    Write(sb, item);
                }
                sb.Append(']');
                break;
            }
            case JsonValueKind.String:
                WriteString(sb, e.GetString()!);
                break;
            case JsonValueKind.Number:
                sb.Append(Number(e.GetRawText()));
                break;
            case JsonValueKind.True: sb.Append("true"); break;
            case JsonValueKind.False: sb.Append("false"); break;
            default: sb.Append("null"); break;
        }
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    internal static string Number(string raw)
    {
        var t = raw.AsSpan();
        bool isIntLiteral = t.Length > 0;
        for (int i = 0; i < t.Length; i++)
        {
            if (!(char.IsAsciiDigit(t[i]) || (i == 0 && t[i] == '-' && t.Length > 1))) { isIntLiteral = false; break; }
        }
        if (isIntLiteral)
            return BigInteger.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

        var d = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
        return Double(d);
    }

    public static string Double(double d)
    {
        if (!double.IsFinite(d)) throw new FormatException("Non-finite numbers are not allowed in a proof-bound document.");
        if (d == 0) return "0e0";

        var r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        bool neg = d < 0;
        int exp = 0;
        var eIdx = r.IndexOfAny(['e', 'E']);
        var mant = r;
        if (eIdx >= 0)
        {
            exp = int.Parse(r[(eIdx + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            mant = r[..eIdx];
        }
        string digits;
        var dot = mant.IndexOf('.');
        if (dot >= 0)
        {
            var frac = mant[(dot + 1)..];
            digits = mant[..dot] + frac;
            exp -= frac.Length;
        }
        else
        {
            digits = mant;
        }
        digits = digits.TrimStart('0');
        while (digits.Length > 1 && digits[^1] == '0')
        {
            digits = digits[..^1];
            exp++;
        }
        if (digits.Length == 0) digits = "0";
        return $"{(neg ? "-" : "")}{digits}e{exp.ToString(CultureInfo.InvariantCulture)}";
    }
}
