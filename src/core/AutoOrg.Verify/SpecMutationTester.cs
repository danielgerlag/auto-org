using System.Collections.Concurrent;
using System.Diagnostics;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>One syntactic mutation of an org spec's implementation (actor handlers / decision tables).</summary>
public sealed record SpecMutant(
    int Id,
    string Operator,
    string Context,
    string Original,
    string Mutated,
    SourceSpan? Location,
    OrgSpec Spec)
{
    public string Description => $"{Context}: `{Original}` → `{Mutated}`";
}

/// <summary>
/// Outcome of verifying one mutant. <c>killed</c> = some check failed (the spec's properties have teeth),
/// <c>survived</c> = every check still passed (weak invariant or bounds), <c>inconclusive</c> = state budget exhausted,
/// <c>error</c> = the mutant could not be checked.
/// </summary>
public sealed record MutantOutcome(SpecMutant Mutant, string Status, string? KilledBy, string? Detail, long ElapsedMs)
{
    /// <summary>Generic guidance for a surviving mutant, keyed by mutation operator.</summary>
    public string? Hint => Status != "survived" ? null : SpecMutator.SurvivorHint(Mutant.Operator);
}

public sealed record MutationReport(
    bool BaselinePassed,
    string? BaselineFailure,
    IReadOnlyList<MutantOutcome> Outcomes,
    long ElapsedMs)
{
    public int Killed => Outcomes.Count(o => o.Status == "killed");
    public int Survived => Outcomes.Count(o => o.Status == "survived");
    public int Inconclusive => Outcomes.Count(o => o.Status is "inconclusive" or "error");

    /// <summary>Killed / (killed + survived), in percent. 100 when there is nothing to score.</summary>
    public double Score => Killed + Survived == 0 ? 100.0 : Math.Round(100.0 * Killed / (Killed + Survived), 1);
}

public sealed record MutationOptions(
    IReadOnlySet<string>? Operators = null,
    IReadOnlySet<string>? VerifyNames = null,
    int MaxStates = 50_000,
    int MaxMutants = int.MaxValue,
    int MaxDegreeOfParallelism = 0);

/// <summary>
/// Generates spec mutants generically over any `.aorg` spec. Only the implementation is mutated (actor handler bodies and
/// decision-table rows); `verify` blocks, bounds, and properties are never touched, so a surviving mutant means the
/// properties/bounds cannot tell the mutated behavior apart from the original.
/// </summary>
public static class SpecMutator
{
    public const string DropRequire = "drop-require";
    public const string DropStashUntil = "drop-stash-until";
    public const string DropRequestApproval = "drop-request-approval";
    public const string DropEmit = "drop-emit";
    public const string DropEscalate = "drop-escalate";
    public const string DropAssign = "drop-assign";
    public const string NegateIf = "negate-if";
    public const string RelationalBoundary = "relational-boundary";
    public const string RelationalInvert = "relational-invert";
    public const string SwapLogical = "swap-logical";
    public const string OffByOne = "off-by-one";

    public static readonly IReadOnlyList<string> AllOperators =
    [
        DropRequire, DropStashUntil, DropRequestApproval, DropEmit, DropEscalate, DropAssign,
        NegateIf, RelationalBoundary, RelationalInvert, SwapLogical, OffByOne
    ];

    public static string? SurvivorHint(string op) => op switch
    {
        DropRequire or DropStashUntil => "No property depends on this guard: add an invariant it protects (or delete the guard if it is truly redundant).",
        DropRequestApproval => "Nothing requires this approval to happen: add an invariant tying the guarded effect to the role's approval.",
        DropEmit => "No property observes this message's downstream effect: add a temporal (`eventually`) or invariant over the receiver's state.",
        DropEscalate => "Escalation is never checked: add a property over `escalated` for the conditions that must escalate.",
        DropAssign => "No property constrains this field update: assert the field's expected value or relationship.",
        NegateIf => "Both branches look the same to the properties: assert what distinguishes the then/else behavior.",
        RelationalBoundary or OffByOne => "Bounds never exercise the boundary: add the boundary value and its neighbours (e.g. N-1, N, N+1) to the verify `bounds`.",
        RelationalInvert or SwapLogical => "The properties do not constrain this condition: strengthen an invariant over the behavior it gates.",
        _ => null
    };

    private static readonly Dictionary<string, string> BoundaryOps = new(StringComparer.Ordinal)
    {
        ["<"] = "<=", ["<="] = "<", [">"] = ">=", [">="] = ">"
    };

    private static readonly Dictionary<string, string> InvertOps = new(StringComparer.Ordinal)
    {
        ["<"] = ">", ["<="] = ">=", [">"] = "<", [">="] = "<=", ["=="] = "!=", ["!="] = "=="
    };

    private sealed record Mutation(string Operator, string Original, string Mutated);

    public static IReadOnlyList<SpecMutant> Generate(OrgSpec spec, IReadOnlySet<string>? operators = null)
    {
        bool On(string op) => operators is null || operators.Contains(op);
        var mutants = new List<SpecMutant>();

        void Add(Mutation m, string context, SourceSpan? location, OrgSpec mutatedSpec) =>
            mutants.Add(new SpecMutant(mutants.Count + 1, m.Operator, context, m.Original, m.Mutated, location, mutatedSpec));

        for (int ai = 0; ai < spec.Actors.Count; ai++)
        {
            var actor = spec.Actors[ai];
            for (int hi = 0; hi < actor.Handlers.Count; hi++)
            {
                var handler = actor.Handlers[hi];
                var context = $"{actor.Name}.on {DisplayMsgType(handler)}";
                foreach (var (newBody, m, origStmt) in MutateStmts(handler.Body, On))
                {
                    var newHandlers = actor.Handlers.ToList();
                    newHandlers[hi] = handler with { Body = newBody };
                    var newActors = spec.Actors.ToList();
                    newActors[ai] = actor with { Handlers = newHandlers };
                    Add(m, context, AorgSourceMap.Get(origStmt) ?? AorgSourceMap.Get(handler), spec with { Actors = newActors });
                }
            }
        }

        for (int di = 0; di < spec.Decisions.Count; di++)
        {
            var dec = spec.Decisions[di];
            for (int ri = 0; ri < dec.Rows.Count; ri++)
            {
                var row = dec.Rows[ri];
                var context = $"decision {dec.Name} row {ri + 1}";
                foreach (var (cond, m) in MutateExpr(row.Condition, On))
                    Add(m, context, AorgSourceMap.Get(row), WithRow(spec, di, ri, row with { Condition = cond }));
                foreach (var (res, m) in MutateExpr(row.Result, On).Where(x => x.M.Operator == OffByOne))
                    Add(m, context, AorgSourceMap.Get(row), WithRow(spec, di, ri, row with { Result = res }));
            }
        }
        return mutants;
    }

    private static string DisplayMsgType(ActorHandler h) =>
        h.HandlerKind == "message" ? h.MsgType : $"{h.HandlerKind} {h.MsgType}";

    private static OrgSpec WithRow(OrgSpec spec, int di, int ri, DecisionRow row)
    {
        var rows = spec.Decisions[di].Rows.ToList();
        rows[ri] = row;
        var decs = spec.Decisions.ToList();
        decs[di] = spec.Decisions[di] with { Rows = rows };
        return spec with { Decisions = decs };
    }

    private static IEnumerable<(IReadOnlyList<ActorStmt> Body, Mutation M, ActorStmt Origin)> MutateStmts(
        IReadOnlyList<ActorStmt> body, Func<string, bool> on)
    {
        for (int i = 0; i < body.Count; i++)
        {
            var st = body[i];
            IReadOnlyList<ActorStmt> Replace(ActorStmt? replacement)
            {
                var copy = body.ToList();
                if (replacement is null) copy.RemoveAt(i);
                else copy[i] = replacement;
                return copy;
            }

            string? dropOp = st switch
            {
                RequireStmt => DropRequire,
                StashUntilStmt => DropStashUntil,
                RequestApprovalStmt => DropRequestApproval,
                EmitStmt => DropEmit,
                EscalateStmt => DropEscalate,
                AssignStmt => DropAssign,
                _ => null
            };
            if (dropOp is not null && on(dropOp))
                yield return (Replace(null), new Mutation(dropOp, AorgSyntax.Print(st), "(removed)"), st);

            switch (st)
            {
                case RequireStmt r:
                    foreach (var (e, m) in MutateExpr(r.Condition, on))
                        yield return (Replace(r with { Condition = e }), m, st);
                    break;
                case StashUntilStmt su:
                    foreach (var (e, m) in MutateExpr(su.Condition, on))
                        yield return (Replace(su with { Condition = e }), m, st);
                    break;
                case AssignStmt a:
                    foreach (var (e, m) in MutateExpr(a.Value, on))
                        yield return (Replace(a with { Value = e }), m, st);
                    break;
                case EmitStmt em:
                    for (int ai = 0; ai < em.Args.Count; ai++)
                    {
                        foreach (var (e, m) in MutateExpr(em.Args[ai], on))
                        {
                            var args = em.Args.ToList();
                            args[ai] = e;
                            yield return (Replace(em with { Args = args }), m, st);
                        }
                    }
                    break;
                case IfStmt ifs:
                    if (on(NegateIf))
                    {
                        var negated = new UnaryExpr("!", ifs.Condition);
                        yield return (Replace(ifs with { Condition = negated }),
                            new Mutation(NegateIf, $"if {AorgSyntax.Print(ifs.Condition)}", $"if {AorgSyntax.Print(negated)}"), st);
                    }
                    foreach (var (e, m) in MutateExpr(ifs.Condition, on))
                        yield return (Replace(ifs with { Condition = e }), m, st);
                    foreach (var (thenB, m, origin) in MutateStmts(ifs.ThenBranch, on))
                        yield return (Replace(ifs with { ThenBranch = thenB }), m, origin);
                    foreach (var (elseB, m, origin) in MutateStmts(ifs.ElseBranch, on))
                        yield return (Replace(ifs with { ElseBranch = elseB }), m, origin);
                    break;
            }
        }
    }

    private static IEnumerable<(Expr E, Mutation M)> MutateExpr(Expr e, Func<string, bool> on)
    {
        switch (e)
        {
            case BinaryExpr b:
            {
                var orig = AorgSyntax.Print(b);
                if (on(RelationalBoundary) && BoundaryOps.TryGetValue(b.Op, out var bop))
                {
                    var m = b with { Op = bop };
                    yield return (m, new Mutation(RelationalBoundary, orig, AorgSyntax.Print(m)));
                }
                if (on(RelationalInvert) && InvertOps.TryGetValue(b.Op, out var iop))
                {
                    var m = b with { Op = iop };
                    yield return (m, new Mutation(RelationalInvert, orig, AorgSyntax.Print(m)));
                }
                if (on(SwapLogical) && b.Op is "&&" or "||")
                {
                    var m = b with { Op = b.Op == "&&" ? "||" : "&&" };
                    yield return (m, new Mutation(SwapLogical, orig, AorgSyntax.Print(m)));
                }
                foreach (var (l, m) in MutateExpr(b.Left, on)) yield return (b with { Left = l }, m);
                foreach (var (r, m) in MutateExpr(b.Right, on)) yield return (b with { Right = r }, m);
                break;
            }
            case UnaryExpr u:
                foreach (var (o, m) in MutateExpr(u.Operand, on)) yield return (u with { Operand = o }, m);
                break;
            case CallExpr c:
                for (int i = 0; i < c.Args.Count; i++)
                {
                    foreach (var (a, m) in MutateExpr(c.Args[i], on))
                    {
                        var args = c.Args.ToList();
                        args[i] = a;
                        yield return (c with { Args = args }, m);
                    }
                }
                break;
            case LiteralExpr { Value: int n } lit when on(OffByOne):
                foreach (var delta in new[] { 1, -1 })
                {
                    var m = lit with { Value = n + delta };
                    yield return (m, new Mutation(OffByOne, AorgSyntax.Print(lit), AorgSyntax.Print(m)));
                }
                break;
        }
    }
}

/// <summary>
/// Spec mutation testing: verifies each mutant with the same pipeline as `aorg verify` (static analysis, decision interval
/// proofs, compositional domain checks, BFS model checking) and reports which mutants survive.
/// </summary>
public static class MutationTester
{
    public static MutationReport Run(OrgSpec spec, MutationOptions? options = null, Action<MutantOutcome>? onOutcome = null)
    {
        options ??= new MutationOptions();
        var sw = Stopwatch.StartNew();
        var verifies = spec.Verifications
            .Where(v => options.VerifyNames is null || options.VerifyNames.Contains(v.Name))
            .ToList();

        var baseline = Check(spec, verifies, options.MaxStates);
        if (baseline.Status != "survived")
            return new MutationReport(false, baseline.KilledBy is null ? baseline.Detail : $"{baseline.KilledBy}: {baseline.Detail}", [], sw.ElapsedMilliseconds);
        if (verifies.Count == 0)
            return new MutationReport(false, "Spec has no `verify` blocks to test mutants against.", [], sw.ElapsedMilliseconds);

        var mutants = SpecMutator.Generate(spec, options.Operators).Take(options.MaxMutants).ToList();
        var results = new ConcurrentDictionary<int, MutantOutcome>();
        var po = new ParallelOptions
        {
            MaxDegreeOfParallelism = options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount
        };
        Parallel.ForEach(mutants, po, mutant =>
        {
            var msw = Stopwatch.StartNew();
            var (status, killedBy, detail) = Check(mutant.Spec, verifies, options.MaxStates);
            var outcome = new MutantOutcome(mutant, status, killedBy, detail, msw.ElapsedMilliseconds);
            results[mutant.Id] = outcome;
            onOutcome?.Invoke(outcome);
        });

        var ordered = results.Values.OrderBy(o => o.Mutant.Id).ToList();
        return new MutationReport(true, null, ordered, sw.ElapsedMilliseconds);
    }

    /// <summary>Runs the `aorg verify` pipeline; "survived" means everything passed.</summary>
    private static (string Status, string? KilledBy, string? Detail) Check(OrgSpec spec, IReadOnlyList<VerifyDecl> verifies, int maxStates)
    {
        try
        {
            var staticErr = StaticAnalyzer.Analyze(spec).FirstOrDefault(d => d.Severity == "ERROR");
            if (staticErr is not null)
                return ("killed", $"static:{staticErr.Code}", staticErr.Message);

            var proof = DecisionIntervalProver.VerifyAll(spec).FirstOrDefault(p => !p.Proved);
            if (proof is not null)
                return ("killed", $"decision:{proof.DecisionName}.{proof.PropertyName}", proof.Counterexample);

            foreach (var v in verifies)
            {
                if (spec.Domains.Count > 0)
                {
                    var comp = CompositionalVerifier.Verify(spec, v);
                    if (comp.UnsupportedReason is { } unsupported)
                        return ("inconclusive", $"{v.Name}:compositional", unsupported);
                    if (!comp.Passed)
                        return ("killed", $"{v.Name}:compositional", string.Join(", ", comp.UnmatchedAssumptions));
                }

                var rep = OrgModelChecker.Verify(spec, v, maxStates);
                if (rep.Passed) continue;
                if (rep.FailureKind == "StateLimitExceeded")
                    return ("inconclusive", $"{v.Name}", rep.ViolatedProperty);
                var trace = rep.CounterexampleTrace is { Count: > 0 } t ? $" (counterexample: {t.Count} steps)" : "";
                return ("killed", $"{v.Name}.{rep.ViolatedProperty}", $"{rep.FailureKind}{trace}");
            }
            return ("survived", null, null);
        }
        catch (Exception ex)
        {
            return ("error", null, ex.Message);
        }
    }
}
