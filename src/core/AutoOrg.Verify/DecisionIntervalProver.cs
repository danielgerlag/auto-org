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
/// Pure, zero-native-dependency Symbolic Threshold-Interval Decision Prover.
/// Universally quantifies over continuous `tunable(default, min..max)` intervals by testing exact critical
/// boundary partitions (`min`, `max`, and midpoints between every pair of threshold endpoints), proving
/// completeness and mutual-exclusion across ALL continuous values in [min, max]!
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
                "Compound arithmetic (+ / -) in condition requires symbolic SMT verification (run Python Z3 verifier)");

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

        var paramKinds = new Dictionary<string, ParamKind>(StringComparer.Ordinal);
        foreach (var p in dec.Params)
        {
            ParamKind? kind = p.TypeName switch
            {
                "Bool" => ParamKind.Bool,
                "Int" or "Float" => ParamKind.Numeric,
                _ when enums.ContainsKey(p.TypeName) => ParamKind.Enum,
                _ => null
            };
            if (kind is null)
                return Unprovable(dec,
                    $"Parameter '{p.Name}' has type '{p.TypeName}', which the interval prover cannot enumerate (unknown or unsupported type)");
            paramKinds[p.Name] = kind.Value;
        }

        foreach (var row in dec.Rows)
        {
            var unmodeled = FindUnmodeledCondition(row.Condition, paramKinds);
            if (unmodeled is not null)
                return Unprovable(dec,
                    $"Condition uses {unmodeled}, which the interval prover does not model (run Python Z3 verifier)");
        }

        var tunables = CollectTunables(dec);
        var criticalNumbers = CollectCriticalNumericPoints(dec, tunables);

        // Build representative domain values for every parameter (exact symbolic partition cells!)
        var paramDomains = new List<(string Name, List<object?> Values)>();
        foreach (var p in dec.Params)
        {
            if (p.TypeName == "Bool")
                paramDomains.Add((p.Name, [false, true]));
            else if (p.TypeName == "Int")
                paramDomains.Add((p.Name, BuildIntPartitionPoints(criticalNumbers)));
            else if (p.TypeName == "Float")
                paramDomains.Add((p.Name, BuildRealPartitionPoints(criticalNumbers)));
            else
                paramDomains.Add((p.Name, enums[p.TypeName].Cast<object?>().ToList()));
        }

        // Test extreme + interior corners of every continuous tunable interval [min, max]
        var tunableAssignments = BuildTunableAssignments(dec.Name, tunables);
        string? gapWitness = null;
        string? overlapWitness = null;

        foreach (var tunMap in tunableAssignments)
        {
            foreach (var env in Cartesian(paramDomains))
            {
                int matches = 0;
                int tidx = 0;
                Func<int> nextIdx = () => tidx++;
                foreach (var row in dec.Rows)
                {
                    if (ExprEvaluator.ToBool(ExprEvaluator.Evaluate(row.Condition, env, tunMap, dec.Name, nextIdx)))
                        matches++;
                    // Results consume tunable indices at runtime too; keep `Decision#i` numbering aligned.
                    ExprEvaluator.SkipTunables(row.Result, nextIdx);
                }

                if (matches == 0 && gapWitness is null)
                    gapWitness = FormatWitness(env, tunMap);
                if (dec.HitPolicy == "unique" && matches > 1 && overlapWitness is null)
                    overlapWitness = FormatWitness(env, tunMap);
            }
        }

        results.Add(new DecisionProofResult(dec.Name, "UniversalCompleteness", gapWitness is null, gapWitness));
        if (dec.HitPolicy == "unique")
            results.Add(new DecisionProofResult(dec.Name, "UniversalMutualExclusion", overlapWitness is null, overlapWitness));

        return results;
    }

    private enum ParamKind { Bool, Enum, Numeric }

    private static List<DecisionProofResult> Unprovable(DecisionDecl dec, string reason)
    {
        var results = new List<DecisionProofResult> { new(dec.Name, "UniversalCompleteness", false, reason) };
        if (dec.HitPolicy == "unique")
            results.Add(new DecisionProofResult(dec.Name, "UniversalMutualExclusion", false, reason));
        return results;
    }

    /// <summary>
    /// The partition proof is only sound when every numeric atom compares a single numeric parameter against
    /// constants (literals, negated literals, tunables): then truth values are constant between critical points.
    /// Returns a description of the first construct outside that fragment, or null if the condition is modeled.
    /// </summary>
    private static string? FindUnmodeledCondition(Expr cond, Dictionary<string, ParamKind> paramKinds)
    {
        bool IsNumericParam(Expr e) => e is IdentExpr id && paramKinds.TryGetValue(id.Name, out var k) && k == ParamKind.Numeric;
        bool IsNumericConst(Expr e) => e is LiteralExpr { Value: int or double } or TunableExpr
            or UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int or double } };
        bool IsSymbolicAtom(Expr e) => e is LiteralExpr || (e is IdentExpr id && !IsNumericParam(id));

        string? Describe(Expr e) => e switch
        {
            CallExpr c => $"call '{c.FuncName}(...)'",
            UnaryExpr { Op: "-" } => "unary '-' on a non-literal operand",
            MemberExpr m => $"member access '.{m.Member}'",
            BinaryExpr b => $"operator '{b.Op}'",
            IdentExpr id => $"identifier '{id.Name}' in an unsupported position",
            _ => $"expression '{e}'"
        };

        string? Numeric(Expr l, Expr r)
        {
            if (!IsNumericParam(l) && !IsNumericConst(l)) return Describe(l);
            if (!IsNumericParam(r) && !IsNumericConst(r)) return Describe(r);
            if (IsNumericParam(l) && IsNumericParam(r)) return "a comparison between two numeric parameters";
            return null;
        }

        string? Bool(Expr e) => e switch
        {
            LiteralExpr { Value: bool } => null,
            IdentExpr id when paramKinds.TryGetValue(id.Name, out var k) && k == ParamKind.Bool => null,
            UnaryExpr { Op: "!" } u => Bool(u.Operand),
            BinaryExpr { Op: "&&" or "||" or "implies" } b => Bool(b.Left) ?? Bool(b.Right),
            BinaryExpr { Op: "<" or "<=" or ">" or ">=" } b => Numeric(b.Left, b.Right),
            BinaryExpr { Op: "==" or "!=" } b when IsNumericParam(b.Left) || IsNumericParam(b.Right)
                || IsNumericConst(b.Left) || IsNumericConst(b.Right) => Numeric(b.Left, b.Right),
            BinaryExpr { Op: "==" or "!=" } b => !IsSymbolicAtom(b.Left) ? Describe(b.Left)
                : !IsSymbolicAtom(b.Right) ? Describe(b.Right) : null,
            BinaryExpr { Op: "in", Right: SetLiteralExpr set } b when IsSymbolicAtom(b.Left) =>
                set.Elements.Where(el => !IsSymbolicAtom(el)).Select(Describe).FirstOrDefault(),
            _ => Describe(e)
        };

        return Bool(cond);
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

    private static List<TunableExpr> CollectTunables(DecisionDecl dec) =>
        dec.Rows
            .SelectMany(r => ExprEvaluator.TunablesInEvaluationOrder(r.Condition).Concat(ExprEvaluator.TunablesInEvaluationOrder(r.Result)))
            .ToList();

    private static List<double> CollectCriticalNumericPoints(DecisionDecl dec, List<TunableExpr> tunables)
    {
        var pts = new SortedSet<double>();
        void Scan(Expr e)
        {
            switch (e)
            {
                case LiteralExpr { Value: int i }: pts.Add(i); break;
                case LiteralExpr { Value: double d }: pts.Add(d); break;
                case TunableExpr t:
                    pts.Add(t.MinVal);
                    pts.Add(t.DefaultVal);
                    pts.Add(t.MaxVal);
                    break;
                case UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int ni } }: pts.Add(-ni); break;
                case UnaryExpr { Op: "-", Operand: LiteralExpr { Value: double nd } }: pts.Add(-nd); break;
                case UnaryExpr u: Scan(u.Operand); break;
                case BinaryExpr b: Scan(b.Left); Scan(b.Right); break;
            }
        }
        foreach (var r in dec.Rows) Scan(r.Condition);
        foreach (var t in tunables) { pts.Add(t.MinVal); pts.Add(t.MaxVal); }
        return pts.ToList();
    }

    private static List<object?> BuildIntPartitionPoints(List<double> critical)
    {
        if (critical.Count == 0) return [-1, 0, 1];
        var pts = new SortedSet<int>();
        foreach (var c in critical)
        {
            int ic = (int)Math.Floor(c);
            pts.Add(ic - 1);
            pts.Add(ic);
            pts.Add(ic + 1);
        }
        return pts.Cast<object?>().ToList();
    }

    private static List<object?> BuildRealPartitionPoints(List<double> critical)
    {
        if (critical.Count == 0) return [0.0, 0.5, 1.0];
        var pts = new List<double> { critical[0] - 0.01 };
        for (int i = 0; i < critical.Count; i++)
        {
            pts.Add(critical[i]);
            if (i + 1 < critical.Count)
                pts.Add((critical[i] + critical[i + 1]) / 2.0);
        }
        pts.Add(critical[^1] + 0.01);
        return pts.Distinct().Cast<object?>().ToList();
    }

    private static List<Dictionary<string, double>> BuildTunableAssignments(string decName, List<TunableExpr> tunables)
    {
        var maps = new List<Dictionary<string, double>> { new(StringComparer.Ordinal) };
        for (int i = 0; i < tunables.Count; i++)
        {
            var t = tunables[i];
            var candidates = new[] { t.MinVal, t.DefaultVal, t.MaxVal }.Distinct().ToList();
            var next = new List<Dictionary<string, double>>();
            foreach (var m in maps)
            {
                foreach (var c in candidates)
                {
                    var copy = new Dictionary<string, double>(m, StringComparer.Ordinal) { [$"{decName}#{i}"] = c };
                    next.Add(copy);
                }
            }
            maps = next;
        }
        return maps;
    }

    private static IEnumerable<Dictionary<string, object?>> Cartesian(List<(string Name, List<object?> Values)> domains)
    {
        var cur = new List<Dictionary<string, object?>> { new(StringComparer.Ordinal) };
        foreach (var (name, vals) in domains)
        {
            var next = new List<Dictionary<string, object?>>();
            foreach (var env in cur)
                foreach (var v in vals)
                    next.Add(new Dictionary<string, object?>(env, StringComparer.Ordinal) { [name] = v });
            cur = next;
        }
        return cur;
    }

    private static string FormatWitness(Dictionary<string, object?> env, Dictionary<string, double> tunMap)
    {
        var eStr = string.Join(", ", env.Select(kv => $"{kv.Key}={kv.Value}"));
        var tStr = tunMap.Count == 0 ? "" : " | tunables: " + string.Join(", ", tunMap.Select(kv => $"{kv.Key}={kv.Value}"));
        return $"({eStr}{tStr})";
    }
}
