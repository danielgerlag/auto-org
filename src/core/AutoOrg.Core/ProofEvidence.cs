using System.Text.Json.Serialization;

namespace AutoOrg.Core;

/// <summary>
/// Proof-carrying evidence for unbounded results. Each obligation names the inductive set the prover actually used
/// (declared invariants by reference, auxiliary lemmas by text), the SHA-256 of every SMT query the encoder derives
/// from the IR and that set, and optionally a solver-independent Alethe proof. A loader re-derives the queries from
/// its own IR, compares digests, and discharges them without trusting the signer or re-running BFS. New evidence
/// kinds and fields are additive: checkers ignore what they do not understand, and unknown kinds are never checked.
/// </summary>
public sealed record ProofEvidence(
    string Format,
    ProofEncoderIdentity Encoder,
    IReadOnlyList<ProofObligationEvidence> Obligations)
{
    public const string FormatV1 = "https://auto-org.dev/proof-evidence/v1";
}

/// <summary>The encoder build that derived the queries; digests only match a checker with the same encoding.</summary>
public sealed record ProofEncoderIdentity(string Tool, string Version, string SmtFormat)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssemblySha256 { get; init; }
}

public static class ProofEvidenceKinds
{
    /// <summary>One actor's inductive step: the conjunction of <c>invariants</c> holds initially and is preserved by every handler.</summary>
    public const string InductiveStep = "inductive_step";
}

/// <summary>
/// Evidence for one obligation. For <see cref="ProofEvidenceKinds.InductiveStep"/>, <c>Subject</c> is the actor and
/// <c>Covers</c> lists the `Verify.Invariant` claims it discharges.
/// </summary>
public sealed record ProofObligationEvidence(
    string Kind,
    string Subject,
    IReadOnlyList<string> Covers,
    IReadOnlyList<ProofInvariantRef> Invariants,
    IReadOnlyList<ProofQueryEvidence> Queries);

/// <summary>
/// A member of an inductive set: either a declared invariant (<c>Verify</c> + <c>Name</c>, whose predicate a checker
/// reads from its own IR, never from the certificate) or an auxiliary <c>Lemma</c> (`forall x in Actor: expr`).
/// </summary>
public sealed record ProofInvariantRef
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Verify { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lemma { get; init; }
}

/// <summary>
/// One SMT-LIB query: <c>sat</c> is the consistency check of the premises, <c>unsat</c> the step obligation.
/// <c>Sha256</c> is over the exact query bytes (`(set-logic ALL)` … `(check-sat)`).
/// </summary>
public sealed record ProofQueryEvidence(string Expected, string Sha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProofArtifact? Proof { get; init; }
}

/// <summary>A solver-independent proof of an <c>unsat</c> query (format <c>alethe</c>, checked with Carcara).</summary>
public sealed record ProofArtifact(string Format, string Sha256, string Text);

/// <summary>A loader's verdict on one evidence obligation.</summary>
public sealed record ProofEvidenceCheck(string Kind, string Subject, bool Checked, string Mode, IReadOnlyList<string> Covers, string Detail);

/// <summary>
/// Claim-level summary of a loader-side evidence check. <c>CheckedFormal</c> holds when the certificate has at least
/// one fuzz-validated unbounded proof and every such proof is covered by a checked obligation.
/// </summary>
public sealed record ProofEvidenceReport(
    IReadOnlyList<ProofEvidenceCheck> Obligations,
    IReadOnlyList<string> CheckedClaims,
    IReadOnlyList<string> UncheckedValidatedClaims,
    int ValidatedClaims)
{
    public bool CheckedFormal => ValidatedClaims > 0 && UncheckedValidatedClaims.Count == 0;

    public static ProofEvidenceReport Summarize(ProofCertificate certificate, IReadOnlyList<ProofEvidenceCheck> checks)
    {
        var props = (certificate.Properties ?? []).Where(p => p is not null).ToList();
        var covered = checks.Where(c => c.Checked && c.Kind == ProofEvidenceKinds.InductiveStep)
            .SelectMany(c => c.Covers).ToHashSet(StringComparer.Ordinal);
        var unbounded = props.Where(p => p.IsUnbounded && p.Result == ProofPropertyResults.Proved).ToList();
        var checkedClaims = unbounded
            .Where(p => p.Kind == "inductive_invariant" && p.Engine == "induction" && covered.Contains($"{p.Verify}.{p.Name}"))
            .Select(p => $"{p.Verify}.{p.Name}").Distinct(StringComparer.Ordinal).ToList();
        var validated = props.Where(p => p.IsValidatedUnboundedProof).ToList();
        var missing = validated
            .Where(p => p.Kind != "inductive_invariant" || !checkedClaims.Contains($"{p.Verify}.{p.Name}", StringComparer.Ordinal))
            .Select(p => $"{p.Verify}.{p.Name}").Distinct(StringComparer.Ordinal).ToList();
        return new ProofEvidenceReport(checks, checkedClaims, missing, validated.Count);
    }
}

/// <summary>Golden conformance vectors bound into a certificate (see <see cref="KernelConformance"/>).</summary>
public sealed record ProofRuntimeBinding(
    string Suite,
    string Kernel,
    string VectorsSha256,
    IReadOnlyList<System.Text.Json.JsonElement> Vectors)
{
    public const string SuiteV1 = "https://auto-org.dev/kernel-conformance/v1";
}

/// <summary>What admission established beyond the accepted certificate itself.</summary>
public sealed record ProofAdmissionDetails
{
    public ProofEvidenceReport? Evidence { get; init; }
    public ProofTransparencyVerification? Transparency { get; init; }
    public int? RuntimeVectorsMatched { get; init; }
    public int AdvisoriesChecked { get; init; }
}
