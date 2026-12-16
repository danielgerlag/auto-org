namespace AutoOrg.Core;

/// <summary>Scalar table analysis shared by static diagnostics and the interval prover.</summary>
internal sealed record DecisionTableAnalysis(string? Unsupported = null, string? Gap = null, string? Overlap = null, int OverlapCount = 0)
{
    public static DecisionTableAnalysis Check(DecisionDecl dec, IReadOnlyDictionary<string, IReadOnlyList<string>> enums)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var cuts = new Dictionary<string, SortedSet<double>>(StringComparer.Ordinal);
        var equality = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in dec.Params)
        {
            if (!types.TryAdd(p.Name, p.TypeName))
                return new($"Duplicate parameter '{p.Name}'");
            if (p.TypeName is "Int" or "Float") cuts[p.Name] = [];
            else if (p.TypeName != "Bool" && (!enums.TryGetValue(p.TypeName, out var values) || values.Count == 0))
                return new($"Parameter '{p.Name}' has type '{p.TypeName}', which the interval prover cannot enumerate (unknown or unsupported type)");
        }

        var comparisons = new List<(BinaryExpr Atom, bool Positive, int Index)>();
        int index = 0;
        foreach (var row in dec.Rows)
        {
            if (!Scan(row.Condition, true))
                return new($"Condition '{row.Condition}' is outside the supported scalar threshold fragment");
            index += ExprEvaluator.TunablesInEvaluationOrder(row.Result).Count();
        }

        bool NumericParam(Expr e) => e is IdentExpr id && cuts.ContainsKey(id.Name);
        bool Numeric(Expr e) => NumericParam(e) || e switch
        {
            LiteralExpr { Value: int } or UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int } } => true,
            LiteralExpr { Value: double d } => double.IsFinite(d),
            UnaryExpr { Op: "-", Operand: LiteralExpr { Value: double d } } => double.IsFinite(d),
            TunableExpr t => double.IsFinite(t.MinVal) && double.IsFinite(t.MaxVal)
                && t.MinVal <= t.DefaultVal && t.DefaultVal <= t.MaxVal,
            _ => false
        };
        bool Symbol(Expr e) => e is LiteralExpr { Value: not (int or double) } || e is IdentExpr && !NumericParam(e);

        bool Scan(Expr e, bool positive)
        {
            switch (e)
            {
                case LiteralExpr { Value: bool }: return true;
                case IdentExpr id: return types.GetValueOrDefault(id.Name) == "Bool";
                case UnaryExpr { Op: "!" } u: return Scan(u.Operand, !positive);
                case BinaryExpr { Op: "&&" or "||" or "implies" } b:
                    return Scan(b.Left, b.Op == "implies" ? !positive : positive) && Scan(b.Right, positive);
                case BinaryExpr { Op: "in", Right: SetLiteralExpr set } b:
                    return Symbol(b.Left) && set.Elements.All(Symbol);
                case BinaryExpr { Op: "==" or "!=" } b when Symbol(b.Left) && Symbol(b.Right): return true;
                case BinaryExpr { Op: "==" or "!=" or ">" or ">=" or "<" or "<=" } b:
                    if (!Numeric(b.Left) || !Numeric(b.Right) || NumericParam(b.Left) && NumericParam(b.Right)) return false;
                    if ((b.Left as IdentExpr ?? b.Right as IdentExpr) is { } param)
                    {
                        var other = b.Left is IdentExpr ? b.Right : b.Left;
                        var (lo, hi) = Range(other);
                        cuts[param.Name].Add(lo);
                        cuts[param.Name].Add(hi);
                        if (b.Op is "==" or "!=") equality.Add(param.Name);
                    }
                    if (b.Left is TunableExpr || b.Right is TunableExpr)
                    {
                        comparisons.Add((b, positive, index));
                        if (b.Left is TunableExpr) index++;
                        if (b.Right is TunableExpr) index++;
                    }
                    return true;
                default: return false;
            }
        }

        var domains = dec.Params.Select(p => p.TypeName switch
        {
            "Bool" => new object[] { false, true },
            "Int" => Integers(cuts[p.Name]),
            "Float" => Floats(cuts[p.Name], equality.Contains(p.Name)),
            _ => enums[p.TypeName].Cast<object>().ToArray()
        }).ToArray();
        var env = new Dictionary<string, object?>(StringComparer.Ordinal);
        var assignment = new Dictionary<string, double>(StringComparer.Ordinal);
        string? gap = null, overlap = null;
        int overlapCount = 0;
        Visit(0);
        return new(Gap: gap, Overlap: overlap, OverlapCount: overlapCount);

        void Visit(int depth)
        {
            if (depth < domains.Length)
            {
                foreach (var value in domains[depth])
                {
                    env[dec.Params[depth].Name] = value;
                    Visit(depth + 1);
                    if (gap is not null && (dec.HitPolicy != "unique" || overlap is not null)) break;
                }
                return;
            }
            if (gap is null && Matches(maximize: false) == 0) gap = Witness();
            if (dec.HitPolicy == "unique" && overlap is null && Matches(maximize: true) is > 1 and var count)
            {
                overlap = Witness();
                overlapCount = count;
            }
        }

        // Each occurrence has its own Decision#i, including inside a short-circuited branch. After
        // reversing polarity under ! and implication antecedents the rows are monotone in those atoms.
        // We can therefore minimize/maximize all row matches simultaneously, without sampling tunables.
        int Matches(bool maximize)
        {
            foreach (var (b, positive, idx) in comparisons)
            {
                var (lMin, lMax) = Range(b.Left, env);
                var (rMin, rMax) = Range(b.Right, env);
                bool want = maximize == positive;
                // Order extrema occur at opposite corners. Equality is also possible in the
                // interior: take the closest pair of points (identical when the ranges intersect).
                var (left, right) = b.Op switch
                {
                    "==" or "!=" when want == (b.Op == "==") => (Math.Clamp(rMin, lMin, lMax), Math.Clamp(lMin, rMin, rMax)),
                    "==" or "!=" => Math.Abs(lMin - rMax) >= Math.Abs(lMax - rMin) ? (lMin, rMax) : (lMax, rMin),
                    _ => want == (b.Op is "<" or "<=") ? (lMin, rMax) : (lMax, rMin)
                };
                var i = idx;
                if (b.Left is TunableExpr) assignment[$"{dec.Name}#{i++}"] = left;
                if (b.Right is TunableExpr) assignment[$"{dec.Name}#{i}"] = right;
            }
            int matches = 0, next = 0;
            int NextIndex() => next++;
            foreach (var row in dec.Rows)
            {
                if (ExprEvaluator.ToBool(ExprEvaluator.Evaluate(row.Condition, env, assignment, dec.Name, NextIndex))) matches++;
                ExprEvaluator.SkipTunables(row.Result, NextIndex);
            }
            return matches;
        }

        string Witness()
        {
            var inputs = string.Join(", ", env.Select(kv => $"{kv.Key}={kv.Value}"));
            var tuning = assignment.Count == 0 ? "" : " | tunables: " + string.Join(", ", assignment.Select(kv => $"{kv.Key}={kv.Value}"));
            return $"({inputs}{tuning})";
        }
    }

    private static (double Min, double Max) Range(Expr e, Dictionary<string, object?>? env = null)
    {
        if (e is TunableExpr t) return (t.MinVal, t.MaxVal);
        double v = ExprEvaluator.ToDouble(ExprEvaluator.Evaluate(e, env ?? []));
        return (v, v);
    }

    private static object[] Integers(SortedSet<double> cuts)
    {
        // The equality band is narrower than a unit, so floor/ceiling and their neighbours suffice.
        var points = new SortedSet<int> { 0 };
        foreach (double c in cuts)
        {
            int n = (int)Math.Clamp(Math.Floor(c), int.MinValue, int.MaxValue);
            points.Add(n);
            if (n > int.MinValue) points.Add(n - 1);
            if (n < int.MaxValue) points.Add(n + 1);
            if (n < int.MaxValue - 1 && c > n) points.Add(n + 2);
        }
        return points.Cast<object>().ToArray();
    }

    private static object[] Floats(SortedSet<double> cuts, bool equality)
    {
        var points = new SortedSet<double>(cuts) { 0.0 };
        NumericPartition.Complete(points, cuts, equality);
        return cuts.Union(points).Cast<object>().ToArray();
    }
}
