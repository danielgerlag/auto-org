using System.Text.Json.Serialization;

namespace AutoOrg.Core;

/// <summary>
/// Per-spec translation validation of an unbounded (induction) proof: concrete <see cref="OrgStepKernel"/> turns of the
/// handlers the proof depends on, each compared with the SMT encoding of the same handler on the same inputs. A sample
/// agrees when the encoding admits the kernel's outcome (post-state, emitted messages, effect requests and branch
/// decisions, or a rollback). This is sampling evidence about the encoder for this particular spec, not a proof.
/// </summary>
/// <param name="Samples">Kernel turns compared with the encoding (random, boundary and solver-generated inputs).</param>
/// <param name="Committed">Samples where the kernel committed and the encoding admitted the same outcome.</param>
/// <param name="RolledBack">Samples where the kernel rolled back, stashed or rejected the turn (a stutter for state proofs).</param>
/// <param name="SolverGenerated">Samples whose inputs came from SMT models targeting a branch, emit, abort or effect.</param>
/// <param name="Untrusted">Samples on executions the encoding marks as unmodelled (counted as potential violations by the proof).</param>
/// <param name="OutsideAssumptions">Generated inputs rejected because they violate the payload facts the proof assumes.</param>
/// <param name="BranchesCovered">`if`/`require`/`stash_until` outcomes the kernel took in some sample.</param>
/// <param name="BranchesFeasible">Branch outcomes the encoding can reach on a trusted execution.</param>
/// <param name="Mismatches">Kernel outcomes the encoding cannot produce: a likely encoder bug.</param>
/// <param name="Seed">The sampling seed (re-run with the same seed to reproduce).</param>
/// <param name="Handlers">The validated handlers, as `Actor on Message`.</param>
public sealed record TranslationValidationEvidence(
    int Samples,
    int Committed,
    int RolledBack,
    int SolverGenerated,
    int Untrusted,
    int OutsideAssumptions,
    int BranchesCovered,
    int BranchesFeasible,
    int Mismatches,
    long Seed,
    IReadOnlyList<string> Handlers)
{
    /// <summary>The first disagreement, with the concrete inputs that reproduce it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FirstMismatch { get; init; }

    /// <summary>Handlers that could not be validated (for example, the encoding does not support them).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Unvalidated { get; init; }

    /// <summary>Every handler was exercised, at least one sample committed, and no kernel outcome fell outside the encoding.</summary>
    [JsonIgnore]
    public bool Agrees => Mismatches == 0 && Committed > 0 && Unvalidated is not { Count: > 0 };

    public static TranslationValidationEvidence Combine(IReadOnlyList<TranslationValidationEvidence> parts)
    {
        if (parts.Count == 1) return parts[0];
        var unvalidated = parts.SelectMany(p => p.Unvalidated ?? []).Distinct(StringComparer.Ordinal).ToList();
        return new TranslationValidationEvidence(
            parts.Sum(p => p.Samples), parts.Sum(p => p.Committed), parts.Sum(p => p.RolledBack),
            parts.Sum(p => p.SolverGenerated), parts.Sum(p => p.Untrusted), parts.Sum(p => p.OutsideAssumptions),
            parts.Sum(p => p.BranchesCovered), parts.Sum(p => p.BranchesFeasible), parts.Sum(p => p.Mismatches),
            parts.Count == 0 ? 0 : parts[0].Seed,
            parts.SelectMany(p => p.Handlers).Distinct(StringComparer.Ordinal).ToList())
        {
            FirstMismatch = parts.Select(p => p.FirstMismatch).FirstOrDefault(m => m is not null),
            Unvalidated = unvalidated.Count == 0 ? null : unvalidated
        };
    }

    public override string ToString() =>
        $"{Samples} kernel turn(s) ({Committed} committed, {RolledBack} rolled back, {SolverGenerated} solver-generated" +
        (Untrusted > 0 ? $", {Untrusted} unmodelled" : "") + $"), branches {BranchesCovered}/{BranchesFeasible}, " +
        $"{Mismatches} mismatch(es), seed {Seed}" +
        (Unvalidated is { Count: > 0 } u ? $"; not validated: {string.Join(", ", u)}" : "");
}
