using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record DecisionProofResult(
    string DecisionName,
    string PropertyName,
    bool Proved,
    string? Counterexample)
{
    public string? SkipReason { get; init; }
    public string? ProofDetail { get; init; }
    public bool Failed => !Proved && SkipReason is null;
}

/// <summary>
/// Solver-free decision proofs over runtime comparison cells and independent tunable intervals.
/// </summary>
public static class DecisionIntervalProver
{
    public static IReadOnlyList<DecisionProofResult> VerifyAll(OrgSpec spec)
    {
        var results = new List<DecisionProofResult>();
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);

        foreach (var dec in spec.Decisions)
        {
            if (dec.HitPolicy is not ("unique" or "first")) continue;
            results.AddRange(VerifyDecision(dec, enums));
        }

        return results;
    }

    private static IReadOnlyList<DecisionProofResult> VerifyDecision(DecisionDecl dec, Dictionary<string, IReadOnlyList<string>> enums)
    {
        var results = new List<DecisionProofResult>();

        if (HasCompoundArithmetic(dec))
            return Unprovable(dec,
                "Compound arithmetic (+ / -) in condition is outside the scalar threshold fragment");

        // Reachable calls in the model cannot establish a universal statement about all judgments.
        if (dec.HasJudgmentParameter())
        {
            foreach (var obligation in dec.UniversalObligations())
            {
                bool proved = dec.HasStructuralProof(obligation);
                results.Add(new(dec.Name, obligation, proved, null)
                {
                    ProofDetail = !proved ? null : obligation == "UniversalCompleteness"
                        ? "Literal true covers all inputs; this does not prove error-free evaluation of guards or results."
                        : "At most one row can match because the table has at most one row.",
                    SkipReason = proved ? null : "Unsupported Judgment predicates; bounded call-site checks are not a universal proof."
                });
            }
            return results;
        }

        var analysis = DecisionTableAnalysis.Check(dec, enums);
        if (analysis.Unsupported is { } reason) return Unprovable(dec, reason);
        results.Add(new DecisionProofResult(dec.Name, "UniversalCompleteness", analysis.Gap is null, analysis.Gap));
        if (dec.HitPolicy == "unique")
            results.Add(new DecisionProofResult(dec.Name, "UniversalMutualExclusion", analysis.Overlap is null, analysis.Overlap));
        return results;
    }

    private static List<DecisionProofResult> Unprovable(DecisionDecl dec, string reason)
    {
        var results = new List<DecisionProofResult> { new(dec.Name, "UniversalCompleteness", false, reason) };
        if (dec.HitPolicy == "unique")
            results.Add(new DecisionProofResult(dec.Name, "UniversalMutualExclusion", false, reason));
        return results;
    }

    private static bool HasCompoundArithmetic(DecisionDecl dec)
    {
        bool Check(Expr e) => e switch
        {
            BinaryExpr { Op: "+" or "-" } => true,
            BinaryExpr b => Check(b.Left) || Check(b.Right),
            UnaryExpr u => Check(u.Operand),
            CallExpr c => c.Args.Any(Check),
            _ => false
        };
        return dec.Rows.Any(r => Check(r.Condition));
    }
}
