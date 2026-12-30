using AutoOrg.Core;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Verify;

public enum DiscoveryEvidence { Proved, Conditional, Bounded, Suggested }

public sealed record DiscoveredInvariant(string Actor, string Declaration, DiscoveryEvidence Evidence,
    int Witnesses, InductionStatus Induction, string Detail, bool? FuzzValidated);

public sealed record DiscoveryScenario(string Name, int States, bool Complete, string? Failure,
    IReadOnlyDictionary<string, string>? Domains, IReadOnlyDictionary<string, string>? Limits,
    IReadOnlyDictionary<string, int>? EffectTriggers, IReadOnlyList<ProofPropertyResult> Monitors);

public sealed record EffectGap(string Operation, string? Actor, string Kind, string Advice);

public sealed record DiscoveryRanking(string Subject, ResponseRanking Ranking, InductionStatus Induction,
    string Detail, bool? FuzzValidated)
{
    public DiscoveryEvidence? Evidence => Induction is InductionStatus.Proved or InductionStatus.ProvedWithLemmas
        ? DiscoveryEvidence.Conditional : null;
}

public sealed record DiscoveryReport(string OrgName, string Solver, int SolverQueries,
    IReadOnlyList<DiscoveryScenario> Scenarios, IReadOnlyList<DiscoveredInvariant> Invariants,
    IReadOnlyList<DiscoveryRanking> Rankings, IReadOnlyList<EffectGap> EffectGaps, IReadOnlyList<string> Diagnostics);

/// <summary>Mine reachable actor states, then check the surviving conjectures as fresh proof obligations.</summary>
public static class InvariantDiscovery
{
    public const int DefaultMaxStates = 10_000;

    public static DiscoveryReport Discover(OrgSpec spec, int maxStates = DefaultMaxStates)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStates);
        if (ProofReferenceBinder.Analyze(spec).FirstOrDefault() is { } error)
            throw new ArgumentException(error.ToString(), nameof(spec));

        var notes = new List<string>();
        if (spec.Verifications.Count == 0)
            notes.Add("No verify block. Add bounds and input clauses to exercise actor state.");
        var scenarios = new List<DiscoveryScenario>();
        var names = spec.Verifications.SelectMany(v => v.Invariants.Concat(v.Temporals).Select(a => a.Name)
            .Concat(v.EffectList.Select(e => e.Name))
            .Concat((v.Responses ?? []).Select(r => r.Name))
            .Concat((v.Precedences ?? []).Select(p => p.Name))).ToHashSet(StringComparer.Ordinal);
        var pools = spec.Actors.Where(a => a.StateFields.Count > 0).ToDictionary(a => a.Name,
            a => Candidates(spec, a, names, notes), StringComparer.Ordinal);
        foreach (var verify in spec.Verifications)
        {
            var result = OrgModelChecker.ObserveForDiscovery(spec, verify, maxStates, (actor, fields) =>
            {
                if (!pools.TryGetValue(actor, out var pool) || pool.Count == 0) return;
                var env = new Dictionary<string, object?> { [pool[0].Assertion.QuantifierVar] = fields };
                pool.RemoveAll(candidate => !candidate.Observe(fields, env));
            });
            // Induction-only claims can stop BFS before it produces any monitor coverage.
            var monitors = verify.HasMonitors && result.Coverage is not null ? ProofCertifier.BoundedResults(verify, result)
                .Where(p => p.Kind is "response" or "precedence")
                .Select(p => p with { Scope = ProofScopes.Bounded }).ToList() : [];
            scenarios.Add(new(verify.Name, result.ExploredStates, result.Passed, result.Passed ? null :
                $"{result.FailureKind}: {result.ViolatedProperty}", result.DerivedDomains, result.EffectiveLimits,
                result.Coverage?.EffectTriggers, monitors));
            if (result.ExploredAllStates && result.Coverage?.EffectTriggers is { } counts)
                foreach (var (effect, count) in counts.Where(c => c.Value == 0))
                    notes.Add($"{verify.Name}.{effect}: effect never triggered. Exercise the call and any approval guard.");
        }

        var selected = new List<Candidate>();
        foreach (var (actor, pool) in pools)
        {
            var useful = pool.Where(c => c.Informative).OrderByDescending(c => c.Priority).ToList();
            if (useful.Count == 0)
                notes.Add($"{actor}: no nontrivial survivors. Check inputs, key bounds and reachable branches.");
            if (useful.Count > 24) notes.Add($"{actor}: checking the first 24 of {useful.Count} surviving candidates.");
            selected.AddRange(useful.Take(24));
        }

        var findings = new List<DiscoveredInvariant>();
        SmtSolverInfo? guardSolver = null;
        int guardQueries = 0;
        bool Excluded(EffectAssertion effect, Expr guard, HashSet<LetCallStmt> unmatched)
        {
            var reason = "";
            guardSolver ??= SmtSolverLocator.Locate(out reason);
            if (guardSolver is null)
            {
                notes.Add($"{effect.Name}: cannot rule out the approval guard without SMT. {reason}");
                return false;
            }
            var check = InductiveInvariantProver.ExcludesGuard(spec, guardSolver, effect, guard, unmatched);
            guardQueries += check.Queries;
            return check.Excluded;
        }
        var gaps = EffectGaps(spec, Excluded).ToList();
        var ranked = spec.Verifications.SelectMany(v => (v.Responses ?? []).Where(r => r.Ranking is not null)
            .Select(r => (Subject: $"{v.Name}.{r.Name}", Ranking: r.Ranking!))).ToList();
        if (selected.Count == 0 && ranked.Count == 0)
            return new(spec.Name, guardSolver?.Description ?? "not run", guardQueries, scenarios, findings, [], gaps, notes);

        var block = "Discovery";
        while (spec.Verifications.Any(v => v.Name == block)) block += "_";
        var synthetic = new VerifyDecl(block, new Dictionary<string, IReadOnlyList<object>>(), [],
            selected.Select(c => c.Assertion).ToList(), []);
        var proof = InductiveInvariantProver.Prove(spec,
            new InductionOptions { Strengthen = false, Solver = guardSolver }, synthetic);
        notes.AddRange(proof.Notes);
        if (proof.OutsideFragmentReasons.Count > 0)
            notes.Add($"Outside the fuzz-validated induction fragment: {string.Join("; ", proof.OutsideFragmentReasons)}.");
        var unavailable = proof.Obligations.FirstOrDefault(o => o.Kind == "solver");
        if (unavailable is not null) notes.Add($"{unavailable.Detail} Install z3/cvc5 or configure AORG_SMT_SOLVER.");
        var rankings = ranked.Select(r =>
        {
            var check = unavailable ?? proof.Obligations.Single(o => o.Kind == "ranked_response" && o.Subject == r.Subject);
            return new DiscoveryRanking(r.Subject, r.Ranking, check.Status, check.Detail, check.FuzzValidated);
        }).ToList();
        var complete = scenarios.Count > 0 && scenarios.All(s => s.Complete);
        int refuted = 0;
        var kept = new List<(NamedAssertion Assertion, DiscoveredInvariant Finding)>();
        foreach (var candidate in selected)
        {
            var a = candidate.Assertion;
            var check = unavailable ?? proof.Obligations.Single(o => o.Kind == "invariant" &&
                o.Covers?.Contains($"{block}.{a.Name}") == true);
            if (check.Status == InductionStatus.Violated)
            {
                refuted++;
                continue;
            }
            var evidence = check.Status switch
            {
                InductionStatus.Proved or InductionStatus.ProvedWithLemmas => DiscoveryEvidence.Proved,
                InductionStatus.Undischarged => DiscoveryEvidence.Conditional,
                _ => complete ? DiscoveryEvidence.Bounded : DiscoveryEvidence.Suggested
            };
            var declaration = $"invariant {a.Name}: forall {a.QuantifierVar} in {a.TargetCollection}: {AorgExprPrinter.Print(a.Predicate)}";
            kept.Add((a, new(a.TargetCollection, declaration, evidence, candidate.Witnesses, check.Status, check.Detail, check.FuzzValidated)));
        }
        var intFields = spec.Actors
            .SelectMany(a => GuaranteedIntegralFields(spec, a).Select(field => (a.Name, field)))
            .ToHashSet();
        findings.AddRange(DropSubsumedNumericBounds(kept, intFields));
        if (refuted > 0)
            notes.Add($"Discarded {refuted} candidate(s) refuted by symbolic checking.");
        return new(spec.Name, proof.Solver, proof.SolverQueries + guardQueries, scenarios, findings, rankings, gaps, notes);
    }

    internal static HashSet<string> GuaranteedIntegralFields(OrgSpec spec, ActorDecl actor)
    {
        if (spec.Migrations.Any(m => m.ActorRules.Any(r => r.ActorName == actor.Name)))
            return new HashSet<string>(StringComparer.Ordinal);

        var emptyEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
        var stateFieldNames = actor.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in actor.StateFields)
        {
            if (f.TypeName != "Int") continue;
            try
            {
                if (ExprEvaluator.Evaluate(f.DefaultValue, emptyEnv) is int)
                    candidates.Add(f.Name);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                // Non-constant or failing default is conservatively excluded.
            }
        }
        if (candidates.Count == 0) return candidates;

        var msgByName = new Dictionary<string, MsgDecl>(StringComparer.Ordinal);
        foreach (var m in spec.Messages) msgByName.TryAdd(m.Name, m);
        var taskByName = new Dictionary<string, RoleTaskDecl>(StringComparer.Ordinal);
        foreach (var t in spec.RoleTaskDecls) taskByName.TryAdd(t.Name, t);

        var handlerInfo = new List<(ActorHandler Handler, List<AssignStmt> Writes, HashSet<string> Shadowed, bool ParamShadowed, HashSet<string> PayloadIntFields)>(actor.Handlers.Count);
        foreach (var h in actor.Handlers)
        {
            var stmts = StaticAnalyzer.FlattenStmts(h.Body).ToList();
            var locals = new HashSet<string>(StringComparer.Ordinal);
            var writes = new List<AssignStmt>();
            foreach (var s in stmts)
            {
                switch (s)
                {
                    case LetJudgeStmt lj: locals.Add(lj.VarName); break;
                    case LetDecideStmt ld: locals.Add(ld.VarName); break;
                    case LetExternStmt le: locals.Add(le.VarName); break;
                    case LetCallStmt lc when lc.VarName is not null: locals.Add(lc.VarName); break;
                    case AssignStmt a:
                        if (stateFieldNames.Contains(a.TargetField)) writes.Add(a);
                        else locals.Add(a.TargetField);
                        break;
                }
            }

            // OrgStepKernel.BuildEvalEnv overlays ParamName, KeyBy (always a string key), and locals over state fields.
            var shadowed = new HashSet<string>(locals, StringComparer.Ordinal) { h.ParamName };
            if (actor.KeyBy is not null) shadowed.Add(actor.KeyBy.Name);
            bool paramShadowed = locals.Contains(h.ParamName) || (actor.KeyBy is not null && actor.KeyBy.Name == h.ParamName);

            var payloadIntFields = new HashSet<string>(StringComparer.Ordinal);
            if (h.HandlerKind == "message")
            {
                if (msgByName.TryGetValue(h.MsgType, out var msg))
                {
                    foreach (var f in msg.Fields)
                        if (f.TypeName == "Int") payloadIntFields.Add(f.Name);
                }
                else if (taskByName.TryGetValue(h.MsgType, out var task))
                {
                    foreach (var f in task.ResponseFields)
                        if (f.TypeName == "Int") payloadIntFields.Add(f.Name);
                }
            }

            handlerInfo.Add((h, writes, shadowed, paramShadowed, payloadIntFields));
        }

        // Greatest fixpoint: drop any candidate field with a write not guaranteed to evaluate to an Int.
        bool changed = true;
        while (changed && candidates.Count > 0)
        {
            changed = false;
            foreach (var (h, writes, shadowed, paramShadowed, payloadIntFields) in handlerInfo)
            {
                foreach (var write in writes)
                {
                    if (!candidates.Contains(write.TargetField)) continue;
                    if (write.SetAdd || !IsGuaranteedIntExpr(write.Value, candidates, shadowed, paramShadowed, h.ParamName, payloadIntFields))
                    {
                        candidates.Remove(write.TargetField);
                        changed = true;
                    }
                }
            }
        }
        return candidates;
    }

    private static bool IsGuaranteedIntExpr(
        Expr expr,
        HashSet<string> candidates,
        HashSet<string> shadowed,
        bool paramShadowed,
        string paramName,
        HashSet<string> payloadIntFields) => expr switch
    {
        LiteralExpr { Value: int } => true,
        IdentExpr id => candidates.Contains(id.Name) && !shadowed.Contains(id.Name),
        MemberExpr { Target: IdentExpr p, Member: var m } =>
            !paramShadowed && p.Name == paramName && payloadIntFields.Contains(m),
        UnaryExpr { Op: "-" } u => IsGuaranteedIntExpr(u.Operand, candidates, shadowed, paramShadowed, paramName, payloadIntFields),
        BinaryExpr { Op: "+" or "-" } b =>
            IsGuaranteedIntExpr(b.Left, candidates, shadowed, paramShadowed, paramName, payloadIntFields) &&
            IsGuaranteedIntExpr(b.Right, candidates, shadowed, paramShadowed, paramName, payloadIntFields),
        CallExpr { FuncName: "size" or "len" or "count", Args.Count: 1 } => true,
        CallExpr { FuncName: "abs", Args.Count: 1 } c =>
            IsGuaranteedIntExpr(c.Args[0], candidates, shadowed, paramShadowed, paramName, payloadIntFields),
        CallExpr { FuncName: "min" or "max", Args.Count: 2 } c =>
            IsGuaranteedIntExpr(c.Args[0], candidates, shadowed, paramShadowed, paramName, payloadIntFields) &&
            IsGuaranteedIntExpr(c.Args[1], candidates, shadowed, paramShadowed, paramName, payloadIntFields),
        _ => false
    };

    internal static IReadOnlyList<DiscoveredInvariant> DropSubsumedNumericBounds(
        IReadOnlyList<(NamedAssertion Assertion, DiscoveredInvariant Finding)> items,
        IReadOnlySet<(string Actor, string Field)>? intFields = null)
    {
        var bounds = new NumericBound?[items.Count];
        for (int i = 0; i < items.Count; i++)
            bounds[i] = TryExtractNumericBound(items[i].Assertion);

        var result = new List<DiscoveredInvariant>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (bounds[i] is { } candidate && IsSubsumed(candidate, items[i].Finding.Evidence, i, items, bounds, intFields))
                continue;
            result.Add(items[i].Finding);
        }
        return result;
    }

    private readonly record struct NumericBound(string Actor, string? Guard, string Field, string Op, double Value);

    private static NumericBound? TryExtractNumericBound(NamedAssertion assertion)
    {
        var (guard, body) = assertion.Predicate is BinaryExpr { Op: "implies" } imp
            ? (AorgExprPrinter.Print(imp.Left), imp.Right)
            : (null, assertion.Predicate);
        if (body is not BinaryExpr { Op: "==" or "<" or "<=" or ">" or ">=" } cmp)
            return null;
        if (IsActorField(cmp.Left, assertion.QuantifierVar, out var leftField) && TryNumericConstant(cmp.Right, out var rightVal))
            return new NumericBound(assertion.TargetCollection, guard, leftField, cmp.Op, rightVal);
        if (TryNumericConstant(cmp.Left, out var leftVal) && IsActorField(cmp.Right, assertion.QuantifierVar, out var rightField))
            return new NumericBound(assertion.TargetCollection, guard, rightField, FlipComparison(cmp.Op), leftVal);
        return null;
    }

    private static bool IsActorField(Expr expr, string quantifierVar, out string field)
    {
        if (expr is MemberExpr { Target: IdentExpr id } m && id.Name == quantifierVar)
        {
            field = m.Member;
            return true;
        }
        field = "";
        return false;
    }

    private static bool TryNumericConstant(Expr expr, out double value)
    {
        switch (expr)
        {
            case LiteralExpr { Value: int i }: value = i; return true;
            case LiteralExpr { Value: long l }: value = l; return true;
            case LiteralExpr { Value: double d } when double.IsFinite(d): value = d; return true;
            case LiteralExpr { Value: float f } when float.IsFinite(f): value = f; return true;
            case LiteralExpr { Value: decimal m }: value = (double)m; return true;
            case UnaryExpr { Op: "-" } u when TryNumericConstant(u.Operand, out var inner):
                value = -inner;
                return double.IsFinite(value);
            case UnaryExpr { Op: "+" } u when TryNumericConstant(u.Operand, out var inner):
                value = inner;
                return double.IsFinite(value);
            default:
                value = 0;
                return false;
        }
    }

    private static string FlipComparison(string op) => op switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => op
    };

    private static int EvidenceRank(DiscoveryEvidence evidence) => evidence switch
    {
        DiscoveryEvidence.Proved => 3,
        DiscoveryEvidence.Conditional => 2,
        DiscoveryEvidence.Bounded => 1,
        _ => 0
    };

    private static bool IsExactIntegerConstant(double value) =>
        double.IsFinite(value) && value >= int.MinValue && value <= int.MaxValue && Math.Truncate(value) == value;

    private static bool IsSubsumed(
        NumericBound weaker,
        DiscoveryEvidence weakerEvidence,
        int weakerIndex,
        IReadOnlyList<(NamedAssertion Assertion, DiscoveredInvariant Finding)> items,
        NumericBound?[] bounds,
        IReadOnlySet<(string Actor, string Field)>? intFields)
    {
        int weakerRank = EvidenceRank(weakerEvidence);
        bool isIntField = intFields is not null && intFields.Contains((weaker.Actor, weaker.Field));
        for (int j = 0; j < items.Count; j++)
        {
            if (j == weakerIndex || bounds[j] is not { } stronger) continue;
            int strongerRank = EvidenceRank(items[j].Finding.Evidence);
            if (strongerRank < weakerRank) continue;
            if (!string.Equals(stronger.Actor, weaker.Actor, StringComparison.Ordinal)) continue;
            if (!string.Equals(stronger.Guard, weaker.Guard, StringComparison.Ordinal)) continue;
            if (!string.Equals(stronger.Field, weaker.Field, StringComparison.Ordinal)) continue;
            if (StrictlySubsumes(stronger, weaker, isIntField) ||
                (stronger.Op == weaker.Op && stronger.Value == weaker.Value && strongerRank > weakerRank))
                return true;
        }
        return false;
    }

    private static bool StrictlySubsumes(NumericBound stronger, NumericBound weaker, bool isIntField)
    {
        if (stronger.Op == "==")
        {
            // ExprEvaluator.ValuesEqual uses an absolute tolerance (< 1e-9), so equality on non-Int fields
            // (e.g. Float) does not imply exact inequalities (5e-10 == 0 holds, but 5e-10 <= 0 does not).
            if (!isIntField || !IsExactIntegerConstant(stronger.Value))
                return false;
            return weaker.Op switch
            {
                "<=" => stronger.Value <= weaker.Value,
                "<" => stronger.Value < weaker.Value,
                ">=" => stronger.Value >= weaker.Value,
                ">" => stronger.Value > weaker.Value,
                _ => false
            };
        }

        // Ordering operators (<, <=, >, >=) compare exact IEEE-754 doubles without tolerance.
        return (stronger.Op, weaker.Op) switch
        {
            ("<", "<") => stronger.Value < weaker.Value,
            ("<", "<=") => stronger.Value <= weaker.Value,
            ("<=", "<") => stronger.Value < weaker.Value,
            ("<=", "<=") => stronger.Value < weaker.Value,
            (">", ">") => stronger.Value > weaker.Value,
            (">", ">=") => stronger.Value >= weaker.Value,
            (">=", ">") => stronger.Value > weaker.Value,
            (">=", ">=") => stronger.Value > weaker.Value,
            _ => false
        };
    }

    private static List<Candidate> Candidates(OrgSpec spec, ActorDecl actor, HashSet<string> names, List<string> notes)
    {
        var declared = spec.Verifications.SelectMany(v => v.Invariants).Where(i => i.TargetCollection == actor.Name).ToList();
        var variable = declared.FirstOrDefault()?.QuantifierVar ?? "x";
        var seen = declared.SelectMany(a => Conjuncts(a.Predicate)).Select(AorgExprPrinter.Print).ToHashSet(StringComparer.Ordinal);
        var initial = ActorInstanceState.CreateInitial(actor);
        var env = new Dictionary<string, object?> { [variable] = initial.Fields };
        var result = new List<Candidate>();
        int index = 0;
        foreach (var expr in InductiveInvariantProver.CandidateExpressions(actor, variable, declared.Select(i => i.Predicate)))
        {
            if (result.Count == 1500)
            {
                notes.Add($"{actor.Name}: stopped at 1500 templates.");
                break;
            }
            if (!seen.Add(AorgExprPrinter.Print(expr))) continue;
            string name;
            do name = $"Discovered{actor.Name}{++index}"; while (!names.Add(name));
            var candidate = new Candidate(new(name, variable, actor.Name, expr), initial.Fields);
            if (Evaluate(expr, env) is true) result.Add(candidate);
        }
        return result;

        static IEnumerable<Expr> Conjuncts(Expr e) => e is BinaryExpr { Op: "&&" } b
            ? Conjuncts(b.Left).Concat(Conjuncts(b.Right)) : [e];
    }

    private static bool? Evaluate(Expr expr, IReadOnlyDictionary<string, object?> env)
    {
        try { return ExprEvaluator.ToBool(ExprEvaluator.Evaluate(expr, env)); }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { return null; }
    }

    private sealed class Candidate(NamedAssertion assertion, IReadOnlyDictionary<string, object?> initial)
    {
        public NamedAssertion Assertion => assertion;
        private IReadOnlyList<string> Fields { get; } = AorgSyntax.ReferencedPaths(assertion.Predicate)
            .OfType<MemberExpr>().Select(m => m.Member).ToList();
        private readonly HashSet<string> _changed = [];
        private bool _consequentFalse;
        public int Witnesses { get; private set; }
        public int Priority => assertion.Predicate switch
        {
            BinaryExpr { Op: "implies", Left: UnaryExpr } => 0,
            BinaryExpr { Op: "implies", Right: MemberExpr or UnaryExpr or BinaryExpr { Op: "in" } } => 4,
            BinaryExpr { Op: "implies" } => 2,
            _ => Fields.Count > 1 ? 3 : 1
        };
        public bool Informative => Witnesses > 0 && _changed.Count == Fields.Count &&
            (assertion.Predicate is not BinaryExpr { Op: "implies" } || _consequentFalse);

        public bool Observe(IReadOnlyDictionary<string, object?> fields, IReadOnlyDictionary<string, object?> env)
        {
            foreach (var field in Fields)
            {
                if (_changed.Contains(field)) continue;
                try
                {
                    if (!ExprEvaluator.ValuesEqual(initial[field], fields[field])) _changed.Add(field);
                }
                catch (InvalidOperationException)
                {
                    // Nonfinite values provide no evidence of variation, even behind a false guard.
                    continue;
                }
            }
            var predicate = assertion.Predicate;
            if (predicate is BinaryExpr { Op: "implies" } implication)
            {
                var triggered = Evaluate(implication.Left, env);
                if (triggered is null) return false;
                if (!triggered.Value)
                {
                    // This optional relevance probe is not part of the short-circuited predicate.
                    _consequentFalse = _consequentFalse || Evaluate(implication.Right, env) is false;
                    return true;
                }
                predicate = implication.Right;
            }
            if (Evaluate(predicate, env) is not true) return false;
            Witnesses++;
            return true;
        }
    }

    private static IEnumerable<EffectGap> EffectGaps(OrgSpec spec, Func<EffectAssertion, Expr, HashSet<LetCallStmt>, bool> excluded)
    {
        var statements = spec.Actors.ToDictionary(a => a, a => a.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).ToList());
        foreach (var tool in spec.Tools.Where(t => t.Effect == EffectKind.ExternalIrreversible))
        foreach (var op in tool.OpDecls)
        {
            var operation = $"{tool.Name}.{op.Name}";
            var args = string.Join(", ", op.Params.Select(p => p.Name));
            var contracts = spec.Verifications.SelectMany(v => v.EffectList)
                .Where(e => e.ToolName == tool.Name && e.OpName == op.Name).ToList();
            var writers = statements.Where(pair => pair.Value.OfType<LetCallStmt>()
                .Any(c => c.ToolName == tool.Name && c.OpName == op.Name)).ToList();
            if (contracts.Count == 0)
                yield return new(operation, writers.Count == 1 ? writers[0].Key.Name : null, "Unprotected",
                    $"No effect contract. Check actual arguments of {operation}({args}) against final state and consider at_most_once by a business key.");
            else if (contracts.All(c => c.Predicate is null))
                yield return new(operation, contracts[0].ActorName, "Arguments",
                    $"Uniqueness alone does not constrain the arguments. Check {operation}({args}) against final state.");
            foreach (var (actor, body) in writers)
            {
                var requests = body.OfType<AssignRoleTaskStmt>().ToList();
                var approvals = contracts.Where(e => e.ActorName == actor.Name && AorgSyntax.ContainsApproval(e.Predicate)).ToList();
                if (requests.Count == 0 && approvals.Count == 0) continue;
                var calls = body.OfType<LetCallStmt>().Where(c => c.ToolName == tool.Name && c.OpName == op.Name);
                bool Matches(AssignRoleTaskStmt request, string role, LetCallStmt call) =>
                    request.RolesExpr is SetLiteralExpr set && set.Elements.Any(e => e is IdentExpr id && id.Name == role ||
                        e is LiteralExpr { Value: string text } && text == role) &&
                    request.PayloadHashExpr is CallExpr { FuncName: "effect_hash" } hash &&
                    hash.Args.Count == op.Params.Count + 1 && hash.Args[0] is LiteralExpr { Value: string name } && name == operation &&
                    call.Args.Select(AorgExprPrinter.Print).SequenceEqual(hash.Args.Skip(1).Select(AorgExprPrinter.Print));
                bool Covered(EffectAssertion effect)
                {
                    (Expr? guard, Expr requirement) = effect.Predicate switch
                    {
                        BinaryExpr { Op: "implies" } b when !AorgSyntax.ContainsApproval(b.Left) => (b.Left, b.Right),
                        BinaryExpr { Op: "||" } b when !AorgSyntax.ContainsApproval(b.Left) => (new UnaryExpr("!", b.Left), b.Right),
                        BinaryExpr { Op: "||" } b when !AorgSyntax.ContainsApproval(b.Right) => (new UnaryExpr("!", b.Right), b.Left),
                        _ => (null, effect.Predicate!)
                    };
                    var unmatched = calls.Where(c => !Binds(requirement, role => requests.Any(r => Matches(r, role, c))))
                        .ToHashSet<LetCallStmt>(ReferenceEqualityComparer.Instance);
                    return unmatched.Count == 0 || guard is not null && excluded(effect, guard, unmatched);
                }
                if (approvals.Count > 0 && approvals.All(Covered)) continue;
                var missing = approvals.Count == 0 ? "No approved_by requirement found." :
                    "Review the approval expression: could not match every call site's arguments and roles or exclude its guard.";
                yield return new(operation, actor.Name, "ApprovalBinding",
                    $"If approval gates this operation, bind the request with `for {operation}({args})` " +
                    $"and require approved_by(role) on the committed arguments. {missing}");
            }
        }

        static bool Binds(Expr predicate, Func<string, bool> matches, bool alternative = false) => predicate switch
        {
            CallExpr { FuncName: "approved_by", Args: [IdentExpr role, ..] } => matches(role.Name),
            BinaryExpr { Op: "||" } b => Binds(b.Left, matches, true) || Binds(b.Right, matches, true),
            BinaryExpr { Op: "&&" } b => Binds(b.Left, matches, alternative) && Binds(b.Right, matches, alternative),
            // A non-approval conjunct is independent, but cannot establish that a guarded alternative is available.
            _ => !alternative && !AorgSyntax.ContainsApproval(predicate)
        };
    }
}
