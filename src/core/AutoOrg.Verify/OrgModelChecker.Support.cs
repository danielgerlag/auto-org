using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    internal static IEnumerable<string> ActorDecisionNames(ActorDecl actor) =>
        actor.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<LetDecideStmt>().Select(d => d.DecisionName);

    internal static HashSet<string> DecisionClosure(IReadOnlyDictionary<string, DecisionDecl> decisions, IEnumerable<string> roots)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            var name = root;
            while (name is not null && reached.Add(name))
                name = decisions.GetValueOrDefault(name)?.Protocol?.ApproversDecisionName;
        }
        return reached;
    }

    /// <summary>
    /// Active decision tunables reachable from actor `decide` statements (including `protocol` inner decisions),
    /// ordered deterministically by declaration and evaluation order.
    /// </summary>
    internal static List<(string DecisionName, int Index, string Key, TunableExpr Expr)> CollectActiveDecisionTunables(OrgSpec spec)
    {
        var decByName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var referenced = DecisionClosure(decByName, spec.Actors.SelectMany(ActorDecisionNames));

        var result = new List<(string DecisionName, int Index, string Key, TunableExpr Expr)>();
        foreach (var dec in spec.Decisions)
        {
            if (!referenced.Contains(dec.Name)) continue;
            var tunableExprs = dec.Utility is not null
                ? dec.Utility.HardConstraints.Concat(dec.Utility.Terms.Select(t => t.ValueExpr))
                : dec.Rows.SelectMany(r => new[] { r.Condition, r.Result });
            int i = 0;
            foreach (var t in tunableExprs.SelectMany(ExprEvaluator.TunablesInEvaluationOrder))
            {
                result.Add((dec.Name, i, $"{dec.Name}#{i}", t));
                i++;
            }
        }
        return result;
    }

    private sealed class MissingTunableException(string key) : Exception
    {
        public string Key { get; } = key;
    }

    /// <summary>
    /// Wraps a state's bound tunables so <see cref="ExprEvaluator.EvaluateDecision"/> stops at the first unbound tunable
    /// it actually reads; the caller then branches over that tunable's region-complete domain.
    /// </summary>
    private sealed class ProbingTunableMap(IReadOnlyDictionary<string, double> inner) : IReadOnlyDictionary<string, double>
    {
        public double this[string key] => TryGetValue(key, out var v) ? v : throw new KeyNotFoundException(key);
        public IEnumerable<string> Keys => inner.Keys;
        public IEnumerable<double> Values => inner.Values;
        public int Count => inner.Count;
        public bool ContainsKey(string key) => inner.ContainsKey(key);
        public IEnumerator<KeyValuePair<string, double>> GetEnumerator() => inner.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => inner.GetEnumerator();

        public bool TryGetValue(string key, out double value)
        {
            if (inner.TryGetValue(key, out value)) return true;
            throw new MissingTunableException(key);
        }
    }

    private static (List<(object? Value, IReadOnlyDictionary<string, double>? DecisionTunables, IReadOnlyDictionary<string, double> StateTunables, string? EvalError)> Outputs, bool BudgetExceeded)
        EvaluateDecisionLazily(
            CheckerContext ctx,
            DecisionDecl dec,
            IReadOnlyDictionary<string, object?> args,
            IReadOnlyDictionary<string, double> stateTunables,
            int maxCandidates)
    {
        if (ctx.JudgeInvariantTunables.TryGetValue(dec.Name, out var fixedTunables))
        {
            object? res;
            string? evalError = null;
            try
            {
                res = ExprEvaluator.EvaluateDecision(dec, args, tunableOverrides: fixedTunables, allDecisions: ctx.Decisions);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                res = null;
                evalError = ex.Message;
            }
            ctx.Cov?.DecisionEvaluated(dec, args, fixedTunables);
            return ([(res, fixedTunables, stateTunables, evalError)], false);
        }

        var outputs = new List<(object?, IReadOnlyDictionary<string, double>?, IReadOnlyDictionary<string, double>, string?)>();
        var stack = new Stack<IReadOnlyDictionary<string, double>>();
        stack.Push(stateTunables);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            object? res;
            string? evalError = null;
            try
            {
                res = ExprEvaluator.EvaluateDecision(dec, args, tunableOverrides: new ProbingTunableMap(cur), allDecisions: ctx.Decisions);
            }
            catch (MissingTunableException missing)
            {
                if (!ctx.TunableByKey.TryGetValue(missing.Key, out var info))
                    throw;
                var vals = ctx.Domains.TunableDomain(info.DecisionName, info.Index, info.Expr);
                for (int i = vals.Count - 1; i >= 0; i--)
                {
                    var next = new Dictionary<string, double>(cur, StringComparer.Ordinal) { [missing.Key] = vals[i] };
                    stack.Push(next);
                }
                continue;
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                res = null;
                evalError = ex.Message;
            }
            ctx.Cov?.DecisionEvaluated(dec, args, cur);
            outputs.Add((res, ExtractDecisionTunables(dec, cur, ctx.Decisions), cur, evalError));
            if (outputs.Count > maxCandidates)
                return (outputs, true);
        }
        return (outputs, false);
    }

    /// <summary>
    /// Sound dead-tunable rule for one decision: if every handler that can call the decision is on a singleton or
    /// `Id`-keyed actor (with no literal `emit` creating new keys), and each such handler is guarded before its `decide`
    /// by a monotonic `Bool` state flag (only ever assigned `true`), then once every instance of those actors has at
    /// least one of its guarding flags `true` (and no suspended turn remains), the decision can never be evaluated again
    /// and its tunables can be dropped from `WorldState.Tunables` without changing any reachable behavior.
    /// </summary>
    private sealed record DeadTunableCaller(string ActorName, ActorHandler Handler, IReadOnlyList<string> MonotonicStopFlags);

    private static Dictionary<string, IReadOnlyList<DeadTunableCaller>> BuildDeadTunableRules(OrgSpec spec, VerifyDecl verify, Dictionary<string, MsgDecl> msgs)
    {
        var rules = new Dictionary<string, IReadOnlyList<DeadTunableCaller>>(StringComparer.Ordinal);
        var activeDecisions = CollectActiveDecisionTunables(spec).Select(t => t.DecisionName).Distinct(StringComparer.Ordinal).ToList();
        if (activeDecisions.Count == 0) return rules;

        var decByName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        // Map each decision to every decision it can reach (itself + protocol inner chain).
        HashSet<string> Calls(string decName)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { decName };
            var cur = decName;
            while (decByName.TryGetValue(cur, out var d) && d.Protocol?.ApproversDecisionName is { } inner && seen.Add(inner))
                cur = inner;
            return seen;
        }

        // Actors that might receive a dynamically constructed string literal as their Id key are excluded conservatively.
        var initialKeysByActor = spec.Actors.ToDictionary(
            a => a.Name,
            a => ResolveBoundedActorKeys(a, verify, msgs).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var dynamicKeyActors = new HashSet<string>(StringComparer.Ordinal);
        void ScanEmits(IReadOnlyList<ActorStmt> stmts)
        {
            foreach (var s in stmts)
            {
                if (s is IfStmt ifs) { ScanEmits(ifs.ThenBranch); ScanEmits(ifs.ElseBranch); continue; }
                if (s is not EmitStmt em) continue;
                foreach (var tgt in em.Targets)
                {
                    var ta = spec.Actors.FirstOrDefault(a => a.Name == tgt);
                    if (ta?.KeyBy is null) continue;
                    if (!msgs.TryGetValue(em.MsgType, out var md)) { dynamicKeyActors.Add(tgt); continue; }
                    int ki = md.Fields.ToList().FindIndex(f => f.Name == ta.KeyBy.Name);
                    if (ki >= 0 && ki < em.Args.Count && em.Args[ki] is LiteralExpr { Value: string lit } && !initialKeysByActor[tgt].Contains(lit))
                        dynamicKeyActors.Add(tgt);
                }
            }
        }
        foreach (var a in spec.Actors)
            foreach (var h in a.Handlers)
                ScanEmits(h.Body);

        // Per actor: Bool state fields that are never assigned anything other than `true`.
        var monotonicFlags = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var a in spec.Actors)
        {
            var bools = a.StateFields.Where(f => f.TypeName == "Bool").Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            void ScanAssigns(IReadOnlyList<ActorStmt> stmts)
            {
                foreach (var s in stmts)
                {
                    switch (s)
                    {
                        case AssignStmt asgn when bools.Contains(asgn.TargetField) && asgn.Value is not LiteralExpr { Value: true }:
                            bools.Remove(asgn.TargetField);
                            break;
                        case IfStmt ifs:
                            ScanAssigns(ifs.ThenBranch);
                            ScanAssigns(ifs.ElseBranch);
                            break;
                    }
                }
            }
            foreach (var h in a.Handlers) ScanAssigns(h.Body);
            monotonicFlags[a.Name] = bools;
        }

        static bool StmtsCall(IReadOnlyList<ActorStmt> stmts, string targetDec, Func<string, HashSet<string>> calls)
        {
            foreach (var s in stmts)
            {
                if (s is LetDecideStmt ld && calls(ld.DecisionName).Contains(targetDec)) return true;
                if (s is IfStmt ifs && (StmtsCall(ifs.ThenBranch, targetDec, calls) || StmtsCall(ifs.ElseBranch, targetDec, calls))) return true;
            }
            return false;
        }

        static void CollectNegatedFlags(Expr e, HashSet<string> mono, List<string> into)
        {
            switch (e)
            {
                case BinaryExpr { Op: "&&" } b:
                    CollectNegatedFlags(b.Left, mono, into);
                    CollectNegatedFlags(b.Right, mono, into);
                    break;
                case UnaryExpr { Op: "!", Operand: IdentExpr id } when mono.Contains(id.Name):
                    into.Add(id.Name);
                    break;
                case BinaryExpr { Op: "==", Left: IdentExpr id1, Right: LiteralExpr { Value: false } } when mono.Contains(id1.Name):
                    into.Add(id1.Name);
                    break;
                case BinaryExpr { Op: "==", Left: LiteralExpr { Value: false }, Right: IdentExpr id2 } when mono.Contains(id2.Name):
                    into.Add(id2.Name);
                    break;
            }
        }

        foreach (var decName in activeDecisions)
        {
            var callers = new List<DeadTunableCaller>();
            bool eligible = true;
            foreach (var a in spec.Actors)
            {
                foreach (var h in a.Handlers)
                {
                    if (!StmtsCall(h.Body, decName, Calls)) continue;
                    if ((a.KeyBy is not null && a.KeyBy.TypeName != "Id") || dynamicKeyActors.Contains(a.Name))
                    {
                        eligible = false;
                        break;
                    }
                    // Collect monotonic `!flag` guards appearing at top-level before any call to `decName`.
                    var stopFlags = new List<string>();
                    foreach (var s in h.Body)
                    {
                        if (s is RequireStmt rq)
                            CollectNegatedFlags(rq.Condition, monotonicFlags[a.Name], stopFlags);
                        else if (StmtsCall([s], decName, Calls))
                            break;
                    }
                    if (stopFlags.Count == 0)
                    {
                        eligible = false;
                        break;
                    }
                    callers.Add(new DeadTunableCaller(a.Name, h, stopFlags.Distinct(StringComparer.Ordinal).ToList()));
                }
                if (!eligible) break;
            }
            if (eligible && callers.Count > 0)
                rules[decName] = callers;
        }
        return rules;
    }

    private static IReadOnlyDictionary<string, double> PruneDeadTunables(CheckerContext ctx, WorldState state)
    {
        if (state.Tunables.Count == 0 || ctx.DeadTunableRules.Count == 0)
            return state.Tunables;

        HashSet<string>? deadDecisions = null;
        foreach (var (decName, callers) in ctx.DeadTunableRules)
        {
            var prefix = decName + "#";
            bool hasBound = false;
            foreach (var k in state.Tunables.Keys)
                if (k.StartsWith(prefix, StringComparison.Ordinal)) { hasBound = true; break; }
            if (!hasBound) continue;

            bool allDead = true;
            foreach (var c in callers)
            {
                if (state.SuspendedTurns.Any(st => st.Session.Actor.Name == c.ActorName && ReferenceEquals(st.Session.Handler, c.Handler)))
                {
                    allDead = false;
                    break;
                }
                if (!state.ActorStates.TryGetValue(c.ActorName, out var byKey) || byKey.Count == 0)
                {
                    allDead = false;
                    break;
                }
                foreach (var inst in byKey.Values)
                {
                    bool stopped = false;
                    foreach (var flag in c.MonotonicStopFlags)
                    {
                        if (inst.Fields.TryGetValue(flag, out var fv) && fv is true)
                        {
                            stopped = true;
                            break;
                        }
                    }
                    if (!stopped) { allDead = false; break; }
                }
                if (!allDead) break;
            }
            if (allDead) (deadDecisions ??= new HashSet<string>(StringComparer.Ordinal)).Add(decName);
        }

        if (deadDecisions is null) return state.Tunables;

        var pruned = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (k, v) in state.Tunables)
        {
            int hash = k.IndexOf('#');
            if (hash > 0 && deadDecisions.Contains(k[..hash])) continue;
            pruned[k] = v;
        }
        return pruned.Count == 0 ? WorldState.EmptyTunables : pruned;
    }

    /// <summary>
    /// Decisions whose tunables are observationally invariant across explorations: every call site passes a single
    /// freshly evaluated `judge` local that is never referenced elsewhere in the handler, and every tunable assignment
    /// in the decision's derived tunable domain produces the exact same set of outputs over that judge's equivalence
    /// cells (with no evaluation errors). The transition systems for all tunable assignments are then isomorphic, so
    /// evaluating with one canonical assignment preserves both safety and liveness without multiplying intermediate states.
    /// </summary>
    private static Dictionary<string, IReadOnlyDictionary<string, double>> BuildJudgeInvariantTunables(
        OrgSpec spec,
        VerifyDecl verify,
        ValueDomains domains,
        Dictionary<string, DecisionDecl> decisions,
        Dictionary<string, JudgeDecl> judges,
        int maxStates)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal);
        var activeByDec = CollectActiveDecisionTunables(spec)
            .GroupBy(t => t.DecisionName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        if (activeByDec.Count == 0) return result;

        static int CountIdentInExpr(Expr e, string name) => e switch
        {
            IdentExpr id => id.Name == name ? 1 : 0,
            MemberExpr m => CountIdentInExpr(m.Target, name),
            UnaryExpr u => CountIdentInExpr(u.Operand, name),
            BinaryExpr b => CountIdentInExpr(b.Left, name) + CountIdentInExpr(b.Right, name),
            CallExpr c => c.Args.Sum(a => CountIdentInExpr(a, name)),
            SetLiteralExpr s => s.Elements.Sum(el => CountIdentInExpr(el, name)),
            _ => 0
        };

        static int CountIdentInStmts(IReadOnlyList<ActorStmt> stmts, string name)
        {
            int count = 0;
            foreach (var s in stmts)
            {
                count += s switch
                {
                    RequireStmt r => CountIdentInExpr(r.Condition, name),
                    StashUntilStmt st => CountIdentInExpr(st.Condition, name),
                    AssignStmt a => CountIdentInExpr(a.Value, name),
                    LetJudgeStmt j => j.Args.Sum(a => CountIdentInExpr(a, name)),
                    LetDecideStmt d => d.Args.Sum(a => CountIdentInExpr(a, name)),
                    LetExternStmt ex => ex.Args.Sum(a => CountIdentInExpr(a, name)),
                    LetCallStmt c => c.Args.Sum(a => CountIdentInExpr(a, name)),
                    AppendMemoryStmt am => CountIdentInExpr(am.EntryExpr, name),
                    CurateMemoryStmt cm => CountIdentInExpr(cm.EntryExpr, name),
                    EmitStmt em => em.Args.Sum(a => CountIdentInExpr(a, name)),
                    AssignRoleTaskStmt rt => rt.Args.Sum(a => CountIdentInExpr(a, name))
                        + CountIdentInExpr(rt.RolesExpr, name)
                        + (rt.PayloadHashExpr is null ? 0 : CountIdentInExpr(rt.PayloadHashExpr, name)),
                    IfStmt ifs => CountIdentInExpr(ifs.Condition, name) + CountIdentInStmts(ifs.ThenBranch, name) + CountIdentInStmts(ifs.ElseBranch, name),
                    _ => 0
                };
            }
            return count;
        }

        foreach (var (decName, tunables) in activeByDec)
        {
            if (!decisions.TryGetValue(decName, out var dec)) continue;
            if (dec.HitPolicy == "protocol" || dec.Params.Count != 1
                || decisions.Values.Any(d => d.Protocol?.ApproversDecisionName == decName)) continue;

            var feedingJudges = new HashSet<string>(StringComparer.Ordinal);
            bool eligible = true;
            foreach (var actor in spec.Actors)
            {
                foreach (var h in actor.Handlers)
                {
                    void CheckCalls(IReadOnlyList<ActorStmt> stmts)
                    {
                        for (int i = 0; i < stmts.Count; i++)
                        {
                            var s = stmts[i];
                            if (s is LetDecideStmt ld && ld.DecisionName == decName)
                            {
                                // A judge in another branch or before a rebinding does not establish
                                // that this argument ranges over the judge cells.
                                if (ld.Args.Count != 1
                                    || ld.Args[0] is not IdentExpr id
                                    || i == 0 || stmts[i - 1] is not LetJudgeStmt judge || judge.VarName != id.Name
                                    || CountIdentInStmts(h.Body, id.Name) != 1)
                                {
                                    eligible = false;
                                    return;
                                }
                                feedingJudges.Add(judge.JudgeName);
                            }
                            else if (s is IfStmt ifs)
                            {
                                CheckCalls(ifs.ThenBranch);
                                if (!eligible) return;
                                CheckCalls(ifs.ElseBranch);
                                if (!eligible) return;
                            }
                        }
                    }
                    CheckCalls(h.Body);
                    if (!eligible) break;
                }
                if (!eligible) break;
            }
            if (!eligible || feedingJudges.Count == 0) continue;

            // Enumerate the decision's tunable assignments (capped at 64 combinations).
            var assignments = new List<Dictionary<string, double>> { new(StringComparer.Ordinal) };
            bool tooMany = false;
            foreach (var t in tunables)
            {
                var vals = domains.TunableDomain(t.DecisionName, t.Index, t.Expr);
                if ((long)assignments.Count * vals.Count > 64) { tooMany = true; break; }
                var next = new List<Dictionary<string, double>>(assignments.Count * vals.Count);
                foreach (var a in assignments)
                    foreach (var v in vals)
                        next.Add(new Dictionary<string, double>(a, StringComparer.Ordinal) { [t.Key] = v });
                assignments = next;
            }
            if (tooMany || assignments.Count <= 1) continue;

            bool invariantAcrossAll = true;
            foreach (var jName in feedingJudges)
            {
                if (!judges.TryGetValue(jName, out var jDecl)) { invariantAcrossAll = false; break; }
                List<Dictionary<string, object?>> cells;
                try { cells = EnumerateJudgeEquivalenceCells(jDecl, spec, verify, maxStates).ToList(); }
                catch (ExpansionException)
                {
                    // Disable the optimization. Only a reachable call should consume the expansion budget.
                    invariantAcrossAll = false;
                    break;
                }
                HashSet<string>? baseline = null;
                foreach (var assign in assignments)
                {
                    var outputs = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var cell in cells)
                    {
                        var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [dec.Params[0].Name] = cell };
                        try
                        {
                            var val = ExprEvaluator.EvaluateDecision(dec, env, tunableOverrides: assign, allDecisions: decisions);
                            var canonical = new StringBuilder();
                            AppendValue(canonical, val, null);
                            outputs.Add(canonical.ToString());
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
                        {
                            invariantAcrossAll = false;
                            break;
                        }
                    }
                    if (!invariantAcrossAll) break;
                    if (baseline is null) baseline = outputs;
                    else if (!baseline.SetEquals(outputs)) { invariantAcrossAll = false; break; }
                }
                if (!invariantAcrossAll) break;
            }

            if (invariantAcrossAll)
                result[decName] = assignments[0];
        }
        return result;
    }

    private static IReadOnlyDictionary<string, double>? ExtractDecisionTunables(
        DecisionDecl dec,
        IReadOnlyDictionary<string, double> stateTunables,
        Dictionary<string, DecisionDecl> allDecisions)
    {
        if (stateTunables.Count == 0) return null;
        Dictionary<string, double>? subset = null;
        void AddFor(DecisionDecl d, int depth)
        {
            if (depth > 8) return;
            var prefix = d.Name + "#";
            foreach (var (k, v) in stateTunables)
            {
                if (k.StartsWith(prefix, StringComparison.Ordinal))
                    (subset ??= new Dictionary<string, double>(StringComparer.Ordinal))[k] = v;
            }
            if (d.HitPolicy == "protocol" && d.Protocol?.ApproversDecisionName is { } innerName
                && allDecisions.TryGetValue(innerName, out var inner))
                AddFor(inner, depth + 1);
        }
        AddFor(dec, 0);
        return subset;
    }

    /// <summary>
    /// Probability thresholds compared (syntactically, by member name) against `.{memberName}` anywhere in decision rows or
    /// actor handlers. Dataflow-tracked thresholds (through locals, decision params and state fields) are added by
    /// <see cref="ValueDomains.JudgeProbabilitySamples"/>.
    /// </summary>
    internal static SortedSet<double> CollectProbabilityCuts(string memberName, OrgSpec spec)
    {
        var cuts = new SortedSet<double>();
        void ScanExpr(Expr e)
        {
            switch (e)
            {
                case BinaryExpr b:
                    if (MentionsMember(b.Left, memberName) || MentionsMember(b.Right, memberName))
                    {
                        AddThreshold(b.Left);
                        AddThreshold(b.Right);
                    }
                    ScanExpr(b.Left);
                    ScanExpr(b.Right);
                    break;
                case UnaryExpr u: ScanExpr(u.Operand); break;
                case CallExpr c: foreach (var a in c.Args) ScanExpr(a); break;
                case MemberExpr m: ScanExpr(m.Target); break;
            }
        }
        void ScanStmts(IReadOnlyList<ActorStmt> stmts)
        {
            foreach (var s in stmts)
            {
                switch (s)
                {
                    case RequireStmt req: ScanExpr(req.Condition); break;
                    case StashUntilStmt su: ScanExpr(su.Condition); break;
                    case AssignStmt a: ScanExpr(a.Value); break;
                    case EmitStmt em: foreach (var arg in em.Args) ScanExpr(arg); break;
                    case IfStmt ifs:
                        ScanExpr(ifs.Condition);
                        ScanStmts(ifs.ThenBranch);
                        ScanStmts(ifs.ElseBranch);
                        break;
                }
            }
        }
        void AddThreshold(Expr e)
        {
            if (e is LiteralExpr { Value: double d } && d is >= 0.0 and <= 1.0) cuts.Add(d);
            else if (e is TunableExpr t) { cuts.Add(Math.Clamp(t.MinVal, 0, 1)); cuts.Add(Math.Clamp(t.DefaultVal, 0, 1)); cuts.Add(Math.Clamp(t.MaxVal, 0, 1)); }
        }
        static bool MentionsMember(Expr e, string name) => e switch
        {
            MemberExpr m => m.Member == name || MentionsMember(m.Target, name),
            _ => false
        };
        foreach (var dec in spec.Decisions)
            foreach (var r in dec.Rows)
                ScanExpr(r.Condition);
        foreach (var act in spec.Actors)
            foreach (var h in act.Handlers)
                ScanStmts(h.Body);
        return cuts;
    }

    /// <summary>
    /// Finite equivalence cells of a judge's output. Every runtime judge driver reports `status = "Uncertain"` (with
    /// fallback values) when a provider call fails or a question cannot be answered, so each value cell is explored
    /// with both `status = "Ok"` and `status = "Uncertain"`.
    /// </summary>
    private static IEnumerable<Dictionary<string, object?>> EnumerateJudgeEquivalenceCells(JudgeDecl judge, OrgSpec spec, VerifyDecl verify, int maxStates)
    {
        var domains = ValueDomains.For(spec, verify);
        var dims = new List<(string Name, IReadOnlyList<object?> Values)> { ("status", JudgeStatusesFor(spec, verify)) };
        foreach (var q in judge.Questions)
        {
            switch (q)
            {
                case NoulQuestion nq:
                    dims.Add((nq.Name, domains.JudgeProbabilitySamples(judge.Name, nq.Name, nq.Name).Cast<object?>().ToList()));
                    break;
                case ChoiceQuestion cq:
                    var confSamples = domains.JudgeProbabilitySamples(judge.Name, $"{cq.Name}.confidence", "confidence");
                    var choiceCells = new List<object?>(CheckedProduct($"{judge.Name}.{cq.Name}", cq.Options.Count, confSamples.Count, maxStates));
                    foreach (var opt in cq.Options.Keys)
                    {
                        foreach (var conf in confSamples)
                            choiceCells.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = opt, ["confidence"] = conf });
                    }
                    dims.Add((cq.Name, choiceCells));
                    break;
                case ScoreQuestion sq:
                    var scoreConfSamples = domains.JudgeProbabilitySamples(judge.Name, $"{sq.Name}.confidence", "confidence");
                    var levels = Math.Max(1, sq.Levels.Count);
                    var scoreCells = new List<object?>(CheckedProduct($"{judge.Name}.{sq.Name}", levels, scoreConfSamples.Count, maxStates));
                    for (int i = 0; i < levels; i++)
                    {
                        foreach (var conf in scoreConfSamples)
                            scoreCells.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["score"] = (double)i, ["confidence"] = conf });
                    }
                    dims.Add((sq.Name, scoreCells));
                    break;
            }
        }

        return EnumerateProduct(judge.Name, dims, maxStates);
    }

    /// <summary>Every `status` a runtime judge driver can return.</summary>
    internal static readonly IReadOnlyList<string> JudgeStatuses = ["Ok", "Uncertain"];

    /// <summary>Judge statuses worth exploring: `Uncertain` cells only differ from `Ok` cells if something reads `.status`.</summary>
    internal static IReadOnlyList<string> JudgeStatusesFor(OrgSpec spec, VerifyDecl verify) =>
        ValueDomains.For(spec, verify).JudgeStatusObserved ? JudgeStatuses : ["Ok"];

    private static IReadOnlyList<object> ToolReturnOutcomes(OrgSpec spec, ValueDomains domains, string toolName, string opName)
    {
        var retType = spec.Tools.FirstOrDefault(t => t.Name == toolName)?.OpDecls.FirstOrDefault(o => o.Name == opName)?.ReturnType ?? "Str";
        return domains.ToolReturnDomain(toolName, opName, retType);
    }

    private static int? FirstViolatedIndex(WorldState state, IReadOnlyList<NamedAssertion> assertions)
    {
        for (int index = 0; index < assertions.Count; index++)
            if (FindAssertionViolation(state, assertions[index]) is not null) return index;
        return null;
    }

    /// <summary>
    /// The first place <paramref name="a"/> fails in <paramref name="state"/>: the violating instance key (null for a
    /// global assertion) and the environment the predicate was evaluated in; null when it holds.
    /// </summary>
    private static (string? Key, Dictionary<string, object?> Env)? FindAssertionViolation(WorldState state, NamedAssertion a)
    {
        if (a.TargetCollection == "__global__")
        {
            // Spend is per request, so the predicate must hold for each request's own tally.
            foreach (var tally in state.CorrelationTallies())
            {
                var gEnv = WorldState.GlobalEnvironment(tally);
                if (!Holds(a.Predicate, gEnv)) return (null, gEnv);
            }
            return null;
        }
        if (!state.ActorStates.TryGetValue(a.TargetCollection, out var instances)) return null;
        foreach (var (key, fields) in instances)
        {
            var env = InstanceEnvironment(state, a.QuantifierVar, key, fields);
            if (!Holds(a.Predicate, env))
                return (key, env);
        }
        return null;
    }

    private static Dictionary<string, object?> InstanceEnvironment(WorldState state, string variable, string key, Instance fields)
    {
        var view = new Dictionary<string, object?>(fields.Fields, StringComparer.Ordinal);
        if (!view.ContainsKey("escalated")) view["escalated"] = state.IsEscalated(key);
        return new(StringComparer.Ordinal) { [variable] = view };
    }

    /// <summary>
    /// Whether <paramref name="predicate"/> holds; one that cannot be evaluated (e.g. a non-finite operand) does not,
    /// matching the kernel's live invariant check (<see cref="OrgStepKernel.CheckLocalInvariants"/>).
    /// </summary>
    private static bool Holds(Expr predicate, IReadOnlyDictionary<string, object?> env)
    {
        try { return ExprEvaluator.ToBool(ExprEvaluator.Evaluate(predicate, env)); }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { return false; }
    }

    private static WorldState BuildInitialState(OrgSpec spec, VerifyDecl verify, Dictionary<string, MsgDecl> msgs)
    {
        var ws = new WorldState();
        foreach (var actor in spec.Actors)
        {
            ws.ActorStates[actor.Name] = new Dictionary<string, Instance>(StringComparer.Ordinal);
            if (actor.KeyBy is null)
            {
                EnsureActorInstance(ws, actor, OrgStepKernel.SingletonKey);
            }
            else
            {
                foreach (var k in ResolveBoundedActorKeys(actor, verify, msgs))
                    EnsureActorInstance(ws, actor, k);
            }
        }
        return ws;
    }

    internal static IReadOnlyList<string> ResolveBoundedActorKeys(ActorDecl actor, VerifyDecl verify, Dictionary<string, MsgDecl> msgs)
    {
        if (actor.KeyBy is null) return [OrgStepKernel.SingletonKey];
        if (verify.Bounds.TryGetValue(ValueDomains.ActorKeysBound(actor.Name), out var byActor) && byActor.Count > 0)
            return byActor.Select(v => v.ToString()!).Distinct(StringComparer.Ordinal).ToList();
        if (verify.Bounds.TryGetValue(actor.KeyBy.Name, out var byField) && byField.Count > 0)
            return byField.Select(v => v.ToString()!).Distinct(StringComparer.Ordinal).ToList();
        if (verify.Bounds.TryGetValue("Id", out var byId) && byId.Count > 0)
            return byId.Select(v => v.ToString()!).Distinct(StringComparer.Ordinal).ToList();
        // Check if any input targeting this actor has an explicit bound on its key-like field
        var inferred = new List<string>();
        foreach (var ext in verify.ExternalEmits.Where(e => e.TargetActor == actor.Name))
        {
            if (!msgs.TryGetValue(ext.MsgType, out var md)) continue;
            var kf = md.Fields.FirstOrDefault(f => f.Name == actor.KeyBy.Name) ?? md.Fields.FirstOrDefault(f => f.TypeName == "Id");
            if (kf is not null && verify.Bounds.TryGetValue(kf.Name, out var kvals))
                inferred.AddRange(kvals.Select(v => v.ToString()!));
        }
        if (inferred.Count > 0) return inferred.Distinct(StringComparer.Ordinal).ToList();
        return ["K1"];
    }

    private static void EnsureActorInstance(WorldState ws, ActorDecl actor, string key)
    {
        if (!ws.ActorStates.TryGetValue(actor.Name, out var byKey))
        {
            byKey = new Dictionary<string, Instance>(StringComparer.Ordinal);
            ws.ActorStates[actor.Name] = byKey;
        }
        if (!byKey.ContainsKey(key))
        {
            var emptyEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var sf in actor.StateFields)
                fields[sf.Name] = ExprEvaluator.Evaluate(sf.DefaultValue, emptyEnv);
            byKey[key] = new Instance(fields);
        }
    }

    private static IEnumerable<Dictionary<string, object?>> EnumerateMessagePayloads(
        MsgDecl msg,
        CheckerContext ctx,
        Dictionary<string, object?>? pinKeyFrom = null,
        string? targetActor = null)
    {
        var dims = new List<(string Name, IReadOnlyList<object?> Values)>();
        foreach (var f in msg.Fields)
        {
            if (pinKeyFrom is not null && f.TypeName == "Id" && pinKeyFrom.TryGetValue(f.Name, out var pinned) && pinned is not null && pinned is not "")
                dims.Add((f.Name, [pinned]));
            else
                dims.Add((f.Name, ctx.Domains.MessageFieldDomain(msg, f, targetActor)));
        }
        return EnumerateProduct(msg.Name, dims, ctx.MaxStates);
    }

    private static int CheckedProduct(string name, int count, int width, int limit)
    {
        if ((long)count * width > limit)
            throw new ExpansionException($"Payload branching for '{name}' exceeded MaxStates={limit}.");
        return count * width;
    }

    private static IEnumerable<Dictionary<string, object?>> EnumerateProduct(string name,
        IReadOnlyList<(string Name, IReadOnlyList<object?> Values)> dims, int limit)
    {
        int product = 1;
        foreach (var (_, values) in dims)
        {
            if (values.Count == 0) yield break;
            product = CheckedProduct(name, product, values.Count, limit);
        }

        // Iterate the product in declaration order without building all the intermediate prefixes.
        var indices = new int[dims.Count];
        for (int n = 0; n < product; n++)
        {
            var payload = new Dictionary<string, object?>(dims.Count, StringComparer.Ordinal);
            for (int i = 0; i < dims.Count; i++)
                payload[dims[i].Name] = dims[i].Values[indices[i]];
            yield return payload;
            for (int i = indices.Length - 1; i >= 0 && ++indices[i] == dims[i].Values.Count; i--)
                indices[i] = 0;
        }
    }

    /// <summary>Correlation key a world input addresses: the target actor's key, else the payload's `Id` fields.</summary>
    private static string[] WorldInputKeys(ExternalEmitSpec ext, MsgDecl mdecl, IReadOnlyDictionary<string, object?> payload, Dictionary<string, ActorDecl> actors)
    {
        if (actors.TryGetValue(ext.TargetActor, out var actor))
            return [OrgStepKernel.ResolveEntityKey(actor, payload)];
        return mdecl.Fields.Where(f => f.TypeName == "Id").Select(f => payload.GetValueOrDefault(f.Name)?.ToString() ?? "").ToArray();
    }

    private static string FormatPayload(Dictionary<string, object?> p) =>
        string.Join(", ", p.Select(kv => kv.Value is IReadOnlyDictionary<string, object?> sub
            ? $"{kv.Key}={sub.GetValueOrDefault("value") ?? sub.GetValueOrDefault("score")}(c={sub.GetValueOrDefault("confidence")})"
            : $"{kv.Key}={FormatPayloadValue(kv.Value)}"));

    private static string FormatPayloadValue(object? v) => v switch
    {
        null => "null",
        string s => s,
        IEnumerable<string> set when v is not System.Collections.IList => "{" + string.Join(", ", set.Order(StringComparer.Ordinal)) + "}",
        System.Collections.IList list => "[" + string.Join(", ", list.Cast<object?>().Select(FormatPayloadValue)) + "]",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    /// <summary>
    /// Records which handlers, `if` branches and decision rows the exploration exercised, and which invariant implication
    /// antecedents ever held, so a PASS that only holds vacuously is reported instead of silently accepted.
    /// </summary>
    private sealed class CoverageTracker
    {
        private readonly OrgSpec _spec;
        private readonly VerifyDecl _verify;
        private readonly HashSet<ActorHandler> _invoked = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<ActorHandler> _completed = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<IfStmt> _thenTaken = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<IfStmt> _elseTaken = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _evaluatedDecisions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<int>> _rowsHit = new(StringComparer.Ordinal);
        private readonly List<(int InvariantIndex, Expr Antecedent)> _antecedents = [];
        private readonly HashSet<int> _antecedentHeld = [];
        private readonly List<TemporalVacuity> _vacuousTemporals = [];
        private readonly Dictionary<string, (int Matches, int Triggers)> _effectCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _triggers = new(StringComparer.Ordinal);
        private readonly List<string> _limits = [];
        private readonly Dictionary<string, SortedSet<string>> _actorKeys = new(StringComparer.Ordinal);

        public IReadOnlyList<string> Limits => _limits;

        public CoverageTracker(OrgSpec spec, VerifyDecl verify)
        {
            _spec = spec;
            _verify = verify;
            foreach (var r in verify.Responses ?? []) _triggers.Add(r.Name, []);
            foreach (var p in verify.Precedences ?? []) _triggers.Add(p.Name, []);
            for (int index = 0; index < verify.Invariants.Count; index++)
                foreach (var ante in Antecedents(verify.Invariants[index].Predicate))
                    _antecedents.Add((index, ante));
        }

        private static IEnumerable<Expr> Antecedents(Expr e) => e switch
        {
            BinaryExpr { Op: "implies" } b => [b.Left],
            BinaryExpr { Op: "&&" } b => Antecedents(b.Left).Concat(Antecedents(b.Right)),
            _ => []
        };

        public void HandlerInvoked(ActorHandler h) => _invoked.Add(h);
        public void Triggered(string property, string key) => _triggers[property].Add(key);

        public void ObserveEffect(EffectAssertion effect, bool triggered)
        {
            var (matches, triggers) = _effectCounts.GetValueOrDefault(effect.Name);
            _effectCounts[effect.Name] = (matches + 1, triggers + (triggered ? 1 : 0));
        }

        public void LimitReached(string note)
        {
            if (!_limits.Contains(note)) _limits.Add(note);
        }

        public void HandlerOutcome(ActorHandler h, TurnOutcome outcome)
        {
            if (outcome == TurnOutcome.Committed)
                _completed.Add(h);
        }

        public void Branch(IfStmt ifs, bool taken)
        {
            if (taken) _thenTaken.Add(ifs);
            else _elseTaken.Add(ifs);
        }

        public void DecisionEvaluated(DecisionDecl dec, IReadOnlyDictionary<string, object?> env, IReadOnlyDictionary<string, double>? tunables)
        {
            _evaluatedDecisions.Add(dec.Name);
            if (dec.HitPolicy is "utility" or "protocol" || dec.Rows.Count == 0) return;
            if (!_rowsHit.TryGetValue(dec.Name, out var hit)) _rowsHit[dec.Name] = hit = [];
            int ti = 0;
            Func<int> next = () => ti++;
            try
            {
                // Same tunable numbering as ExprEvaluator.EvaluateDecision (condition first, then result).
                for (int i = 0; i < dec.Rows.Count; i++)
                {
                    bool matched = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(dec.Rows[i].Condition, env, tunables, dec.Name, next));
                    ExprEvaluator.SkipTunables(dec.Rows[i].Result, next);
                    if (!matched) continue;
                    hit.Add(i);
                    if (dec.HitPolicy == "first") break;
                }
            }
            catch (InvalidOperationException)
            {
                // The checker surfaces evaluation errors itself; coverage just stops recording this evaluation.
            }
        }

        public void ObserveInitialTemporals(WorldState initial, ulong holds)
        {
            for (int i = 0; i < _verify.Temporals.Count; i++)
            {
                if ((holds & (1UL << i)) == 0) continue;
                var t = _verify.Temporals[i];
                var empty = initial.ActorStates.TryGetValue(t.TargetCollection, out var instances) && instances.Count == 0;
                _vacuousTemporals.Add(new(i, t.Name, empty ? t.TargetCollection : null));
            }
        }

        public void ObserveState(WorldState state)
        {
            foreach (var (actorName, instances) in state.ActorStates)
            {
                if (!_actorKeys.TryGetValue(actorName, out var keys))
                    _actorKeys[actorName] = keys = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var k in instances.Keys)
                    keys.Add(k);
            }
            for (int i = 0; i < _antecedents.Count; i++)
            {
                if (_antecedentHeld.Contains(i)) continue;
                var (index, ante) = _antecedents[i];
                try
                {
                    foreach (var env in AssertionEnvs(state, _verify.Invariants[index]))
                    {
                        if (ExprEvaluator.ToBool(ExprEvaluator.Evaluate(ante, env)))
                        {
                            _antecedentHeld.Add(i);
                            break;
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        private static IEnumerable<Dictionary<string, object?>> AssertionEnvs(WorldState state, NamedAssertion a)
        {
            if (a.TargetCollection == "__global__")
            {
                foreach (var tally in state.CorrelationTallies())
                    yield return WorldState.GlobalEnvironment(tally);
                yield break;
            }
            if (!state.ActorStates.TryGetValue(a.TargetCollection, out var instances)) yield break;
            foreach (var (key, fields) in instances)
                yield return InstanceEnvironment(state, a.QuantifierVar, key, fields);
        }

        public VerificationCoverage Build()
        {
            var findings = new List<string>();
            int handlersTotal = 0, branchesTotal = 0, branchesTaken = 0, rowsTotal = 0, rowsHit = 0;
            var decidedBy = new SortedSet<string>(StringComparer.Ordinal);

            foreach (var actor in _spec.Actors)
            {
                foreach (var h in actor.Handlers)
                {
                    handlersTotal++;
                    var label = Label(actor, h);
                    bool invoked = _invoked.Contains(h);
                    if (!invoked)
                        findings.Add($"Coverage: handler never exercised: {label}");
                    else if (!_completed.Contains(h))
                        findings.Add($"Coverage: handler never completed (every activation was guard-blocked or stashed): {label}");

                    foreach (var ifs in IfStmts(h.Body, decidedBy))
                    {
                        branchesTotal += 2;
                        bool thenTaken = _thenTaken.Contains(ifs);
                        bool elseTaken = _elseTaken.Contains(ifs);
                        branchesTaken += (thenTaken ? 1 : 0) + (elseTaken ? 1 : 0);
                        if (!invoked) continue;
                        if (!thenTaken)
                            findings.Add($"Coverage: branch never taken: `if {ExprText(ifs.Condition)}` was never true in {label}");
                        if (!elseTaken)
                            findings.Add($"Coverage: branch never taken: `if {ExprText(ifs.Condition)}` was never false in {label}");
                    }
                }
            }

            foreach (var decName in decidedBy)
            {
                var dec = _spec.Decisions.FirstOrDefault(d => d.Name == decName);
                if (dec is null || dec.HitPolicy is "utility" or "protocol") continue;
                rowsTotal += dec.Rows.Count;
                var hit = _rowsHit.GetValueOrDefault(decName) ?? [];
                rowsHit += hit.Count;
                if (!_evaluatedDecisions.Contains(decName)) continue;
                for (int i = 0; i < dec.Rows.Count; i++)
                {
                    if (hit.Contains(i)) continue;
                    findings.Add($"Coverage: decision row never selected: {decName} row {i + 1} (`when {ExprText(dec.Rows[i].Condition)} => {ExprText(dec.Rows[i].Result)}`)");
                }
            }

            var vacuous = new List<string>();
            var vacuousIndices = new HashSet<int>();
            for (int index = 0; index < _verify.Invariants.Count; index++)
            {
                var inv = _verify.Invariants[index];
                if (_actorKeys.TryGetValue(inv.TargetCollection, out var keys) && keys.Count == 0)
                {
                    vacuousIndices.Add(index);
                    vacuous.Add($"{inv.Name} (vacuous: `forall` over {inv.TargetCollection} was always empty; check the actor key bounds)");
                }
            }
            for (int i = 0; i < _antecedents.Count; i++)
            {
                if (_antecedentHeld.Contains(i)) continue;
                var (index, ante) = _antecedents[i];
                var a = _verify.Invariants[index];
                if (_actorKeys.TryGetValue(a.TargetCollection, out var keys) && keys.Count == 0) continue;
                vacuousIndices.Add(index);
                vacuous.Add($"{a.Name} (vacuous: antecedent `{ExprText(ante)}` never held in any reachable state)");
            }
            findings.AddRange(vacuous.Select(v => $"Vacuity: invariant {v}"));
            findings.AddRange(_vacuousTemporals.Select(t => $"Vacuity: temporal {t.Description}"));
            foreach (var (property, keys) in _triggers)
                if (keys.Count == 0) findings.Add($"Vacuity: temporal {property} (vacuous: trigger never occurred)");

            var effectTriggers = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var effect in _verify.EffectList)
            {
                var (matches, triggers) = _effectCounts.GetValueOrDefault(effect.Name);
                effectTriggers[effect.Name] = triggers;
                findings.Add($"Coverage: effect {effect.Name} on {effect.ToolName}.{effect.OpName} from {effect.ActorName}: matches={matches}, triggers={triggers}");
                if (triggers == 0)
                    findings.Add($"Vacuity: effect {effect.Name} " + (matches == 0
                        ? "never matched a committed call" : "matched calls but the implication antecedent never held"));
            }
            var unprotected = (from tool in _spec.Tools
                               where tool.Effect == EffectKind.ExternalIrreversible
                               from op in tool.OpDecls
                               where !_verify.EffectList.Any(e => e.ToolName == tool.Name && e.OpName == op.Name)
                               select $"{tool.Name}.{op.Name}").ToList();
            findings.AddRange(unprotected.Select(op => $"Coverage: unprotected irreversible operation: {op}"));

            var actorKeyCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var actor in _spec.Actors)
                actorKeyCounts[actor.Name] = _actorKeys.TryGetValue(actor.Name, out var ks) ? ks.Count : 0;

            return new VerificationCoverage(
                handlersTotal, _completed.Count, branchesTotal, branchesTaken, rowsTotal, rowsHit, findings, vacuous, actorKeyCounts)
            {
                VacuousInvariantIndices = vacuousIndices,
                VacuousTemporals = _vacuousTemporals,
                EffectTriggers = effectTriggers.Count == 0 ? null : effectTriggers,
                UnprotectedOperations = unprotected,
                TriggerCounts = _triggers.ToDictionary(kv => kv.Key, kv => kv.Value.Count, StringComparer.Ordinal)
            };
        }

        internal static string Label(ActorDecl actor, ActorHandler h) => h.HandlerKind switch
        {
            "timer" or "reminder" => $"{actor.Name}.on {h.HandlerKind} {h.MsgType}",
            _ => $"{actor.Name}.on {h.MsgType} from {string.Join("|", h.AllowedSources)}"
        };

        private static IEnumerable<IfStmt> IfStmts(IReadOnlyList<ActorStmt> stmts, SortedSet<string> decidedBy)
        {
            foreach (var s in stmts)
            {
                if (s is LetDecideStmt ld) decidedBy.Add(ld.DecisionName);
                if (s is not IfStmt ifs) continue;
                yield return ifs;
                foreach (var inner in IfStmts(ifs.ThenBranch, decidedBy)) yield return inner;
                foreach (var inner in IfStmts(ifs.ElseBranch, decidedBy)) yield return inner;
            }
        }
    }

    internal static string ExprText(Expr e)
    {
        static string Wrap(Expr x) => x is BinaryExpr ? $"({ExprText(x)})" : ExprText(x);
        static string Lit(object? v) => v switch
        {
            null => "null",
            string s => $"\"{s}\"",
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => v.ToString() ?? ""
        };
        return e switch
        {
            LiteralExpr l => Lit(l.Value),
            TunableExpr t => $"tunable({Lit(t.DefaultVal)}, {Lit(t.MinVal)}..{Lit(t.MaxVal)})",
            IdentExpr i => i.Name,
            MemberExpr m => $"{Wrap(m.Target)}.{m.Member}",
            SetLiteralExpr s => "{" + string.Join(", ", s.Elements.Select(ExprText)) + "}",
            UnaryExpr u => $"{u.Op}{Wrap(u.Operand)}",
            BinaryExpr b => $"{Wrap(b.Left)} {b.Op} {Wrap(b.Right)}",
            CallExpr c => $"{c.FuncName}({string.Join(", ", c.Args.Select(ExprText))})",
            _ => e.ToString() ?? ""
        };
    }
}
