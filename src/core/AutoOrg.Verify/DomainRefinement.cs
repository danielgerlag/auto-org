using System.Globalization;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Verify;

/// <summary>A value <see cref="DomainRefiner"/> adds to one input domain, and why.</summary>
public sealed record RefinedValue(object Value, string Source);

/// <summary>
/// Extra representatives for the input domains of one verify block, keyed by their `Msg.field` bound name. Applying it
/// merges the values into the block's `bounds`, so the refined abstraction is reproducible by pasting
/// <see cref="AsBounds"/> into the `.aorg` file. Refinement only adds values: it can turn a bounded PASS into a
/// violation, never the reverse.
/// </summary>
public sealed record DomainRefinement(IReadOnlyDictionary<string, IReadOnlyList<RefinedValue>> Added, IReadOnlyList<string> Notes)
{
    public bool IsEmpty => Added.Count == 0;

    public VerifyDecl Apply(VerifyDecl verify)
    {
        if (IsEmpty) return verify;
        var bounds = new Dictionary<string, IReadOnlyList<object>>(verify.Bounds, StringComparer.Ordinal);
        foreach (var (name, values) in Added)
            bounds[name] = (bounds.GetValueOrDefault(name) ?? []).Concat(values.Select(v => v.Value)).ToList();
        return verify with { Bounds = bounds };
    }

    /// <summary>The added values as `bounds` entries (sorted), as recorded in a certificate.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> AsBounds() =>
        new SortedDictionary<string, IReadOnlyList<string>>(
            Added.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.Select(v => ValueDomains.FormatValue(v.Value)).ToList()),
            StringComparer.Ordinal);

    public string Describe() => string.Join(" ", AsBounds().Select(kv => $"{kv.Key}={{{string.Join(", ", kv.Value)}}}"));
}

/// <summary>The bounded result of one verify block before and after <see cref="DomainRefinement"/>.</summary>
public sealed record DomainRefinementOutcome(
    VerifyDecl Refined,
    DomainRefinement Refinement,
    VerificationReport Baseline,
    VerificationReport Report,
    IReadOnlyList<string> NewlyCovered,
    IReadOnlyList<string> NewBoundaries)
{
    public bool VerdictChanged => Baseline.Passed != Report.Passed || Baseline.FailureKind != Report.FailureKind;

    /// <summary>True when the refined domains reached behaviour the derived domains missed.</summary>
    public bool Changed => VerdictChanged || NewlyCovered.Count > 0 || NewBoundaries.Count > 0;

    /// <summary>Human-readable `[DOMAIN]` findings: what the refined domains reached and which values got there.</summary>
    public IReadOnlyList<string> Findings()
    {
        var name = Refined.Name;
        var values = Refinement.Describe();
        var list = new List<string>();
        if (VerdictChanged && Report.FailureKind == "StateLimitExceeded")
            list.Add($"{name}: refined domains exceed the state budget ({Report.ViolatedProperty}), so the refined check is inconclusive; " +
                     $"raise MaxStates or add the most relevant values to `bounds`. Added {values}.");
        else if (VerdictChanged)
            list.Add($"{name}: refined domains change the verdict {Verdict(Baseline)} -> {Verdict(Report)}" +
                     $"{(Report.ViolatedProperty is { } p ? $" ({p})" : "")}; the derived domains missed it. Added {values}.");
        foreach (var c in NewlyCovered)
            list.Add($"{name}: refined domains reach {c}, which the derived domains never did. Added {values}.");
        foreach (var b in NewBoundaries)
            list.Add($"{name}: refined domains reach the boundary of {b}, which the derived domains never did. Added {values}.");
        return list;
    }

    private static string Verdict(VerificationReport r) => r.Passed ? "PASS" : r.FailureKind switch
    {
        "StateLimitExceeded" => "INCONCLUSIVE",
        "Vacuity" => "VACUOUS",
        _ => "VIOLATION"
    };
}

/// <summary>
/// Closes part of the "finite samples" gap of bounded verification from the prover side. Derived domains
/// (<see cref="ValueDomains"/>) are exact only for one scalar compared with constants; the SMT encoding knows every
/// comparison and arithmetic step of the handlers. <see cref="Plan"/> turns values the solver singled out
/// (<see cref="InductiveInvariantProver.HarvestDomainValues"/>) and cheap static candidates
/// (<see cref="ValueDomains.GapOf"/>) into extra representatives for the block's input fields; <see cref="Refine"/>
/// re-runs BFS on them and reports what the original domains missed.
/// </summary>
public static class DomainRefiner
{
    public const int DefaultMaxPerField = 4;

    public static DomainRefinement Plan(OrgSpec spec, VerifyDecl verify, DomainHarvest? harvest, int maxPerField = DefaultMaxPerField)
    {
        var domains = ValueDomains.For(spec, verify);
        var notes = new List<string>();
        if (!domains.AutoDerive)
        {
            notes.Add($"{verify.Name}: domain refinement needs derived domains (`AutoDomains: {{false}}` uses only the listed bounds).");
            return new(new Dictionary<string, IReadOnlyList<RefinedValue>>(), notes);
        }

        var harvested = harvest?.Values ?? [];
        var added = new SortedDictionary<string, IReadOnlyList<RefinedValue>>(StringComparer.Ordinal);
        foreach (var (msg, field, present) in InputFields(spec, verify, domains))
        {
            var key = $"msg:{msg}.{field.Name}";
            var cls = domains.ClassOf(key);
            var have = present.Where(ExprEvaluator.IsNumeric).Select(ExprEvaluator.ToDouble).ToHashSet();
            var picked = new List<RefinedValue>();

            void Offer(object raw, string source)
            {
                if (picked.Count >= maxPerField || Coerce(raw, field.TypeName) is not { } value) return;
                if (have.Add(ExprEvaluator.ToDouble(value))) picked.Add(new(value, source));
            }

            // Values found for this very field first, then values of fields it flows into or is compared with.
            foreach (var h in harvested.Where(h => h.Origin == key)) Offer(h.Value, h.Source);
            foreach (var h in harvested.Where(h => h.Origin != key && domains.ClassOf(h.Origin) == cls))
                Offer(h.Value, $"{h.Source}, via {h.Origin[(h.Origin.IndexOf(':') + 1)..]}");
            if (domains.GapOf(key, field.TypeName, present) is { } gap)
                foreach (var v in gap.Suggested) Offer(v, "difference of the constants this value is compared with");
            if (picked.Count > 0) added[ValueDomains.QualifiedBound(msg, field.Name)] = picked;
        }
        return new(added, notes);
    }

    /// <summary>Numeric input fields the bounded search enumerates for this block, with their current domains.</summary>
    internal static IEnumerable<(string Msg, FieldDecl Field, IReadOnlyList<object> Domain)> InputFields(OrgSpec spec, VerifyDecl verify, ValueDomains domains)
    {
        foreach (var route in verify.InputRoutes(spec).GroupBy(r => r.MsgType, StringComparer.Ordinal))
        {
            if (spec.Messages.FirstOrDefault(m => m.Name == route.Key) is not { } msg) continue;
            foreach (var f in msg.Fields.Where(f => IsNumeric(f.TypeName)))
            {
                var targets = route.Select(r => r.Target).ToList();
                if (targets.Any(t => spec.Actors.FirstOrDefault(a => a.Name == t)?.KeyBy?.Name == f.Name)) continue;
                var domain = targets.SelectMany(t => domains.MessageFieldDomain(msg, f, t)).ToList();
                yield return (msg.Name, f, domain);
            }
        }
        foreach (var rt in spec.RoleTaskDecls.Where(rt => spec.Actors.Any(a => a.Handlers.Any(h => h.MsgType == rt.Name))))
            foreach (var rf in rt.ResponseFields.Where(f => IsNumeric(f.TypeName)))
                yield return (rt.Name, new FieldDecl(rf.Name, rf.TypeName), domains.RoleTaskFieldDomain(rt, rf));
    }

    private static bool IsNumeric(string type) => type is "Int" or "Int64" or "Float" or "Double" or "Decimal";

    private static object? Coerce(object raw, string type)
    {
        if (!ExprEvaluator.IsNumeric(raw)) return null;
        var d = ExprEvaluator.ToDouble(raw);
        if (!double.IsFinite(d)) return null;
        return type switch
        {
            "Int" => double.IsInteger(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : null,
            "Int64" => double.IsInteger(d) && Math.Abs(d) < 9.2e18 ? d is >= int.MinValue and <= int.MaxValue ? (int)d : (object)(long)d : null,
            _ => d
        };
    }

    /// <summary>
    /// Re-runs BFS on the refined domains and compares it with the derived ones: the verdict, coverage findings (handlers,
    /// branches, decision rows) and which per-actor invariant comparisons are ever exactly on their boundary.
    /// </summary>
    public static DomainRefinementOutcome Refine(OrgSpec spec, VerifyDecl verify, DomainRefinement refinement, bool failOnVacuity = false)
    {
        var refined = refinement.Apply(verify);
        var (baseline, baseHits) = Run(spec, verify, failOnVacuity);
        if (refinement.IsEmpty) return new(refined, refinement, baseline, baseline, [], []);
        var (report, hits) = Run(spec, refined, failOnVacuity);
        var newlyCovered = baseline.Coverage is { } b && report.Coverage is { } r && baseline.ExploredAllStates && report.ExploredAllStates
            ? b.Findings.Except(r.Findings, StringComparer.Ordinal)
                .Select(f => Covered(f))
                .OfType<string>()
                .ToList()
            : [];
        var newBoundaries = hits.Where(h => !baseHits.ContainsKey(h.Key)).OrderBy(h => h.Key, StringComparer.Ordinal)
            .Select(h => $"{h.Key} ({h.Value})").ToList();
        return new(refined, refinement, baseline, report, newlyCovered, newBoundaries);
    }

    // Findings name what was never reached; once reached, say what now is. Other findings (effect counts) are not reach facts.
    private static string? Covered(string finding)
    {
        foreach (var (prefix, reached) in new[]
        {
            ("Coverage: branch never taken: ", "the branch "),
            ("Coverage: handler never exercised: ", "the handler "),
            ("Coverage: handler never completed (every activation was guard-blocked or stashed): ", "a completed turn of "),
            ("Coverage: decision row never selected: ", "the decision row ")
        })
            if (finding.StartsWith(prefix, StringComparison.Ordinal))
                return reached + finding[prefix.Length..].Replace(" was never ", " being ", StringComparison.Ordinal);
        return null;
    }

    private static (VerificationReport Report, Dictionary<string, string> BoundaryHits) Run(OrgSpec spec, VerifyDecl verify, bool failOnVacuity)
    {
        var comparisons = verify.Invariants
            .Where(i => spec.Actors.Any(a => a.Name == i.TargetCollection))
            .SelectMany(i => Comparisons(i.Predicate).Select(c => (Actor: i.TargetCollection, i.QuantifierVar, Cmp: c)))
            .ToList();
        var hits = new Dictionary<string, string>(StringComparer.Ordinal);
        var report = OrgModelChecker.VerifyObservingInstances(spec, verify.BoundedPart(), failOnVacuity, (actor, fields) =>
        {
            foreach (var (target, v, cmp) in comparisons)
            {
                if (target != actor) continue;
                var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [v] = fields };
                try
                {
                    var l = ExprEvaluator.Evaluate(cmp.Left, env);
                    var r = ExprEvaluator.Evaluate(cmp.Right, env);
                    if (l is null || r is null || !ExprEvaluator.IsNumeric(l) || !ExprEvaluator.IsNumeric(r)) continue;
                    if (Math.Abs(ExprEvaluator.ToDouble(l) - ExprEvaluator.ToDouble(r)) < 1e-9)
                        hits.TryAdd($"{actor} `{AorgExprPrinter.Print(cmp)}`", $"{AorgExprPrinter.Print(cmp.Left)} = {Render(l)}");
                }
                catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { }
            }
        });
        return (report, hits);
    }

    private static string Render(object v) => v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v.ToString() ?? "";

    private static IEnumerable<BinaryExpr> Comparisons(Expr e) => e switch
    {
        BinaryExpr { Op: "<" or "<=" or ">" or ">=" or "==" or "!=" } b => [b],
        BinaryExpr b => Comparisons(b.Left).Concat(Comparisons(b.Right)),
        UnaryExpr u => Comparisons(u.Operand),
        _ => []
    };
}
