using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record DecisionProofResult(
    string DecisionName,
    string PropertyName,
    bool Proved,
    string? Counterexample);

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

        // Structured Judgment<J> tables are verified via OrgModelChecker threshold cells
        if (dec.Params.Any(p => IsJudgmentType(p.TypeName)))
            return results;

        var analysis = DecisionTableAnalysis.Check(dec, enums);
        if (analysis.Unsupported is { } reason) return Unprovable(dec, reason);
        results.Add(new DecisionProofResult(dec.Name, "UniversalCompleteness", analysis.Gap is null, analysis.Gap));
        if (dec.HitPolicy == "unique")
            results.Add(new DecisionProofResult(dec.Name, "UniversalMutualExclusion", analysis.Overlap is null, analysis.Overlap));
        return results;
    }

    private static bool IsJudgmentType(string typeName) =>
        typeName == "Judgment" || typeName.StartsWith("Judgment<", StringComparison.Ordinal);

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
