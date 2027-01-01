namespace AutoOrg.Core;

public static class ExprEvaluator
{
    public static object? Evaluate(
        Expr expr,
        IReadOnlyDictionary<string, object?> env,
        IReadOnlyDictionary<string, double>? tunableOverrides = null,
        string? tunableKeyPrefix = null,
        Func<int>? nextTunableIndex = null)
    {
        switch (expr)
        {
            case LiteralExpr lit:
                return lit.Value;

            case TunableExpr tun:
                if (tunableOverrides is not null && nextTunableIndex is not null)
                {
                    var key = $"{tunableKeyPrefix}#{nextTunableIndex()}";
                    if (tunableOverrides.TryGetValue(key, out var v))
                        return v;
                }
                return tun.DefaultVal;

            case IdentExpr id:
                if (env.TryGetValue(id.Name, out var bound))
                    return bound;
                // Bare enum/role symbol resolves to its symbolic identifier string
                return id.Name;

            case MemberExpr mem:
                var target = Evaluate(mem.Target, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex);
                if (target is OrgFile orgFile)
                    target = orgFile.ToDictionary();
                if (target is IReadOnlyDictionary<string, object?> roDict && roDict.TryGetValue(mem.Member, out var rv))
                    return rv;
                if (target is IDictionary<string, object?> dict && dict.TryGetValue(mem.Member, out var dv))
                    return dv;
                return null;

            case SetLiteralExpr setLit:
                var items = setLit.Elements.Select(el => Evaluate(el, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex)).ToList();
                return items.All(x => x is null or string) ? items.Cast<string?>().ToHashSet(StringComparer.Ordinal) : items.ToHashSet();

            case UnaryExpr un when un.Op == "!":
                return !ToBool(Evaluate(un.Operand, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex));

            case UnaryExpr un when un.Op == "-":
            {
                var ov = Evaluate(un.Operand, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex);
                return ov is int oi ? -oi : (object)(-ToDouble(ov));
            }

            case BinaryExpr bin:
                return EvaluateBinary(bin, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex);

            case CallExpr call:
                var args = call.Args.Select(a => Evaluate(a, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex)).ToList();
                return call.FuncName switch
                {
                    "effect_hash" => EffectContracts.Hash(args),
                    "approved_by" when env is EffectContracts.Environment effect => effect.ApprovedBy(args[0]),
                    "approved_by" => throw new InvalidOperationException("approved_by is only valid in an effect predicate."),
                    "is_empty" when args.Count == 1 => args[0] switch
                    {
                        null or "" => true,
                        string => false,
                        System.Collections.IDictionary or IReadOnlyDictionary<string, object?> or OrgFile => false,
                        IEnumerable<string> s => !s.Any(),
                        ISet<object?> set => set.Count == 0,
                        System.Collections.IList list => list.Count == 0,
                        _ => false
                    },
                    "non_empty" or "not_empty" when args.Count == 1 => args[0] switch
                    {
                        null or "" => false,
                        string => true,
                        System.Collections.IDictionary or IReadOnlyDictionary<string, object?> or OrgFile => true,
                        IEnumerable<string> s2 => s2.Any(),
                        ISet<object?> set => set.Count != 0,
                        System.Collections.IList list => list.Count > 0,
                        _ => true
                    },
                    "size" or "len" or "count" when args.Count == 1 => args[0] switch
                    {
                        ICollection<string> c => c.Count,
                        ISet<object?> set => set.Count,
                        IEnumerable<string> e => e.Count(),
                        string str => str.Length,
                        System.Collections.IDictionary or IReadOnlyDictionary<string, object?> or OrgFile => 0,
                        System.Collections.IList list => list.Count,
                        null => 0,
                        _ => 0
                    },
                    "min" when args.Count == 2 => args[0] is int i0 && args[1] is int i1 ? Math.Min(i0, i1) : (object)Math.Min(ToDouble(args[0]), ToDouble(args[1])),
                    "max" when args.Count == 2 => args[0] is int i0 && args[1] is int i1 ? Math.Max(i0, i1) : (object)Math.Max(ToDouble(args[0]), ToDouble(args[1])),
                    "abs" when args.Count == 1 => args[0] is int i0 ? Math.Abs(i0) : (object)Math.Abs(ToDouble(args[0])),
                    "hash" => string.Join(":", args.Select(a => a?.ToString() ?? "")),
                    _ => throw new InvalidOperationException($"Unknown function or invalid arity: '{call.FuncName}' ({args.Count} arguments).")
                };

            default:
                throw new InvalidOperationException($"Unsupported expression: {expr}");
        }
    }

    /// <summary>
    /// Tunables of <paramref name="expr"/> in the order <see cref="Evaluate"/> numbers them, so verifiers
    /// assign `Decision#i` keys exactly as the runtime does.
    /// </summary>
    public static IEnumerable<TunableExpr> TunablesInEvaluationOrder(Expr expr)
    {
        switch (expr)
        {
            case TunableExpr t: yield return t; break;
            case UnaryExpr u: foreach (var t in TunablesInEvaluationOrder(u.Operand)) yield return t; break;
            case BinaryExpr b:
                foreach (var t in TunablesInEvaluationOrder(b.Left)) yield return t;
                foreach (var t in TunablesInEvaluationOrder(b.Right)) yield return t;
                break;
            case CallExpr c: foreach (var a in c.Args) foreach (var t in TunablesInEvaluationOrder(a)) yield return t; break;
            case MemberExpr m: foreach (var t in TunablesInEvaluationOrder(m.Target)) yield return t; break;
            case SetLiteralExpr s: foreach (var el in s.Elements) foreach (var t in TunablesInEvaluationOrder(el)) yield return t; break;
        }
    }

    public static void SkipTunables(Expr expr, Func<int>? nextTunableIndex)
    {
        if (nextTunableIndex is null) return;
        foreach (var _ in TunablesInEvaluationOrder(expr)) nextTunableIndex();
    }

    private static object? EvaluateBinary(
        BinaryExpr bin,
        IReadOnlyDictionary<string, object?> env,
        IReadOnlyDictionary<string, double>? tunableOverrides,
        string? tunableKeyPrefix,
        Func<int>? nextTunableIndex)
    {
        if (bin.Op == "&&")
        {
            var lv = ToBool(Evaluate(bin.Left, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex));
            if (!lv) { SkipTunables(bin.Right, nextTunableIndex); return false; }
            return ToBool(Evaluate(bin.Right, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex));
        }
        if (bin.Op == "||")
        {
            var lv = ToBool(Evaluate(bin.Left, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex));
            if (lv) { SkipTunables(bin.Right, nextTunableIndex); return true; }
            return ToBool(Evaluate(bin.Right, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex));
        }
        if (bin.Op == "implies")
        {
            var lv = ToBool(Evaluate(bin.Left, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex));
            if (!lv) { SkipTunables(bin.Right, nextTunableIndex); return true; }
            return ToBool(Evaluate(bin.Right, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex));
        }

        var l = Evaluate(bin.Left, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex);
        var r = Evaluate(bin.Right, env, tunableOverrides, tunableKeyPrefix, nextTunableIndex);

        return bin.Op switch
        {
            "==" => ValuesEqual(l, r),
            "!=" => !ValuesEqual(l, r),
            "<" => ToDouble(l) < ToDouble(r),
            "<=" => ToDouble(l) <= ToDouble(r),
            ">" => ToDouble(l) > ToDouble(r),
            ">=" => ToDouble(l) >= ToDouble(r),
            "+" => l is int li && r is int ri ? checked(li + ri) : (object)(ToDouble(l) + ToDouble(r)),
            "-" => l is int li2 && r is int ri2 ? checked(li2 - ri2) : (object)(ToDouble(l) - ToDouble(r)),
            "in" => Members(r)?.Contains(Convert.ToString(l, System.Globalization.CultureInfo.InvariantCulture)) == true,
            "subset_of" => Members(l) is { } sub && Members(r) is { } sup && sub.All(sup.Contains),
            _ => throw new InvalidOperationException($"Unknown binary operator '{bin.Op}'")
        };
    }

    private static IEnumerable<string>? Members(object? value) => value switch
    {
        IEnumerable<string> strings => strings.Select(x => x ?? ""),
        ISet<object?> or System.Collections.IList => ((System.Collections.IEnumerable)value).Cast<object?>()
            .Select(item => Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture) ?? ""),
        _ => null
    };

    public static bool ValuesEqual(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (IsNumeric(a) && IsNumeric(b)) return Math.Abs(ToDouble(a) - ToDouble(b)) < 1e-9;
        if (a is ISet<string> sa && b is ISet<string> sb) return sa.SetEquals(sb);
        if (a is ISet<object?> || b is ISet<object?>)
        {
            static IEnumerable<string?> Keys(object set) => ((IEnumerable<object?>)set)
                .Select(x => x is null ? null : Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture));
            return a is (ISet<string> or ISet<object?>) && b is (ISet<string> or ISet<object?>)
                && Keys(a).ToHashSet(StringComparer.Ordinal).SetEquals(Keys(b));
        }
        if (a is OrgFile fa) a = fa.ToDictionary();
        if (b is OrgFile fb) b = fb.ToDictionary();
        if (a is IReadOnlyDictionary<string, object?> da && b is IReadOnlyDictionary<string, object?> db)
        {
            if (da.Count != db.Count) return false;
            foreach (var (k, va) in da)
                if (!db.TryGetValue(k, out var vb) || !ValuesEqual(va, vb)) return false;
            return true;
        }
        if (a is System.Collections.IList la && b is System.Collections.IList lb)
        {
            if (la.Count != lb.Count) return false;
            for (int i = 0; i < la.Count; i++)
                if (!ValuesEqual(la[i], lb[i])) return false;
            return true;
        }
        return string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal);
    }

    public static bool IsNumeric(object? v) => v is int or long or float or double or decimal;
    public static double ToDouble(object? v) => v switch
    {
        int i => i,
        long l => l,
        double d when !double.IsNaN(d) && !double.IsInfinity(d) => d,
        float f when !float.IsNaN(f) && !float.IsInfinity(f) => f,
        decimal m => (double)m,
        string s when double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p)
                      && !double.IsNaN(p) && !double.IsInfinity(p) => p,
        _ => throw new InvalidOperationException($"Invalid numeric operand: '{v ?? "null"}'.")
    };

    public static bool ToBool(object? v) => v switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var pb) && pb,
        _ => v is not null
    };

    public static object? EvaluateDecision(
        DecisionDecl decision,
        IReadOnlyDictionary<string, object?> argsEnv,
        IReadOnlyDictionary<string, double>? tunableOverrides = null,
        IReadOnlyDictionary<string, DecisionDecl>? allDecisions = null)
    {
        int tunableIdx = 0;
        Func<int> nextIdx = () => tunableIdx++;

        if (decision.HitPolicy == "utility" && decision.Utility is not null)
        {
            foreach (var req in decision.Utility.HardConstraints)
            {
                if (!ToBool(Evaluate(req, argsEnv, tunableOverrides, decision.Name, nextIdx)))
                    return -1.0; // Infeasible / vetoed by hard constraint
            }

            double score = 0.0;
            foreach (var term in decision.Utility.Terms)
            {
                double raw = ToDouble(Evaluate(term.ValueExpr, argsEnv, tunableOverrides, decision.Name, nextIdx));
                double span = term.MaxVal - term.MinVal;
                double norm = span <= 0 ? 0.0 : Math.Clamp((raw - term.MinVal) / span, 0.0, 1.0);
                score += term.Weight * norm;
            }
            return Math.Round(score, 6);
        }

        if (decision.HitPolicy == "protocol" && decision.Protocol is not null)
        {
            if (decision.Protocol.ApproversDecisionName is { } target)
            {
                if (allDecisions is null || !allDecisions.TryGetValue(target, out var inner) ||
                    inner.HitPolicy != "collect" || inner.ReturnType != decision.ReturnType ||
                    !inner.Params.SequenceEqual(decision.Params) || inner.Params.Any(p => !argsEnv.ContainsKey(p.Name)))
                    throw new InvalidOperationException($"Protocol '{decision.Name}' cannot bind approver decision '{target}'.");
                return EvaluateDecision(inner, argsEnv, tunableOverrides, allDecisions);
            }
            return new HashSet<string>(decision.Protocol.StaticApprovers, StringComparer.Ordinal);
        }

        if (decision.HitPolicy == "collect")
        {
            var collected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in decision.Rows)
            {
                if (ToBool(Evaluate(row.Condition, argsEnv, tunableOverrides, decision.Name, nextIdx)))
                {
                    var val = Evaluate(row.Result, argsEnv, tunableOverrides, decision.Name, nextIdx);
                    if (val is IEnumerable<string> items)
                        foreach (var it in items) collected.Add(it);
                    else if (val is not null)
                        collected.Add(val.ToString()!);
                }
                else
                {
                    SkipTunables(row.Result, nextIdx);
                }
            }
            return collected;
        }

        var matches = new List<object?>();
        foreach (var row in decision.Rows)
        {
            if (ToBool(Evaluate(row.Condition, argsEnv, tunableOverrides, decision.Name, nextIdx)))
            {
                var res = Evaluate(row.Result, argsEnv, tunableOverrides, decision.Name, nextIdx);
                if (decision.HitPolicy == "first") return res;
                matches.Add(res);
            }
            else
            {
                SkipTunables(row.Result, nextIdx);
            }
        }

        if (decision.HitPolicy == "unique")
        {
            if (matches.Count != 1)
                throw new InvalidOperationException($"Decision '{decision.Name}' unique policy violated: matched {matches.Count} rows.");
            return matches[0];
        }

        return matches.FirstOrDefault();
    }
}
