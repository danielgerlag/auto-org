using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    /// <summary>Bound key: `SymmetryReduction: {false}` turns symmetry reduction off.</summary>
    public const string SymmetryReductionBound = "SymmetryReduction";
    /// <summary>Bound key: `PartialOrderReduction: {false}` turns partial-order reduction off.</summary>
    public const string PartialOrderReductionBound = "PartialOrderReduction";
    private const int MaxSymmetricIds = 5;

    private sealed class ReductionPlan
    {
        /// <summary>Non-identity renamings of interchangeable `Id` values (symmetry reduction), or null when off.</summary>
        public List<Func<string, string>>? Renamings { get; set; }
        public PartialOrderReduction? Por { get; set; }
        public List<string> Applied { get; } = [];
    }

    private static bool BoundDisabled(VerifyDecl verify, string key) =>
        verify.Bounds.TryGetValue(key, out var v) && v.Count > 0 && !ExprEvaluator.ToBool(v[0]);

    private static ReductionPlan PlanReductions(CheckerContext ctx)
    {
        var plan = new ReductionPlan();
        // Obligations track concrete keys, opaque approval hashes, payloads and global step counts.
        if (ctx.Verify.HasMonitors || ctx.Verify.EffectList.Count > 0) return plan;
        if (!BoundDisabled(ctx.Verify, SymmetryReductionBound) && SymmetricIds(ctx) is { } ids)
        {
            plan.Renamings = Permutations(ids).Skip(1).Select(perm =>
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < ids.Count; i++) map[ids[i]] = perm[i];
                return (Func<string, string>)(s => map.TryGetValue(s, out var r) ? r : s);
            }).ToList();
            plan.Applied.Add($"symmetry: `Id` values {{{string.Join(", ", ids.Select(i => $"\"{i}\""))}}} are interchangeable, so states equal up to renaming them are explored once");
        }
        else if (!BoundDisabled(ctx.Verify, PartialOrderReductionBound) && PartialOrderReduction.TryCreate(ctx) is { } por)
        {
            plan.Por = por;
            plan.Applied.Add($"partial-order: steps of different `{por.KeyField}` correlation keys that commute are not interleaved in every order");
        }
        return plan;
    }

    private static IEnumerable<string[]> Permutations(IReadOnlyList<string> items)
    {
        if (items.Count <= 1) { yield return items.ToArray(); yield break; }
        for (int i = 0; i < items.Count; i++)
        {
            var rest = items.Where((_, j) => j != i).ToList();
            foreach (var tail in Permutations(rest))
                yield return [items[i], .. tail];
        }
    }

    /// <summary>
    /// The `Id` values that no part of the verified model can tell apart (so renaming them maps reachable states to
    /// reachable states and preserves every invariant, temporal property and coverage fact), or null if there aren't
    /// at least two. Any doubt disables the reduction: a literal or domain mentioning one of them, an operation that
    /// can observe more than equality (string length, numeric parsing), or a function that builds new strings.
    /// </summary>
    private static List<string>? SymmetricIds(CheckerContext ctx)
    {
        if (!ctx.Verify.Bounds.TryGetValue("Id", out var raw)) return null;
        var ids = raw.Select(v => v as string).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count < 2 || ids.Count > MaxSymmetricIds || ids.Any(i => i is null or "")) return null;
        var idSet = new HashSet<string>(ids!, StringComparer.Ordinal);
        // Coercions the evaluator applies to strings (numbers, booleans) must not tell the values apart.
        if (ids.Any(i => double.TryParse(i, NumberStyles.Float, CultureInfo.InvariantCulture, out _) || bool.TryParse(i, out _))) return null;
        if (ids.Select(i => i!.Length).Distinct().Count() != 1) return null;

        bool Partial(IEnumerable<object?> values)
        {
            var hit = values.OfType<string>().Where(idSet.Contains).Distinct(StringComparer.Ordinal).Count();
            return hit != 0 && hit != idSet.Count;
        }

        foreach (var (key, values) in ctx.Verify.Bounds)
            if (key != "Id" && Partial(values)) return null;
        foreach (var actor in ctx.Spec.Actors.Where(a => a.KeyBy is not null))
            if (Partial(ResolveBoundedActorKeys(actor, ctx.Verify, ctx.Msgs))) return null;
        foreach (var m in ctx.Spec.Messages)
            foreach (var f in m.Fields)
                if (Partial(ctx.Domains.MessageFieldDomain(m, f))) return null;
        foreach (var t in ctx.Spec.Tools)
            foreach (var op in t.OpDecls)
                if (Partial(ctx.Domains.ToolReturnDomain(t.Name, op.Name, op.ReturnType))) return null;
        foreach (var e in ctx.Spec.ExternFunctions)
            if (Partial(ctx.Domains.ExternReturnDomain(e, e.Name))) return null;

        var names = new HashSet<string>(StringComparer.Ordinal);
        names.UnionWith(ctx.Spec.Enums.SelectMany(e => e.Values));
        names.UnionWith(ctx.Spec.Roles.Select(r => r.Name));
        names.UnionWith(ctx.Spec.Judges.SelectMany(j => j.Questions.OfType<ChoiceQuestion>().SelectMany(q => q.Options.Keys)));
        names.UnionWith(ctx.Spec.Decisions.Where(d => d.Protocol is not null).SelectMany(d => d.Protocol!.StaticApprovers));
        names.UnionWith(JudgeStatuses);
        bool unsafeExpr = false;
        var assertions = ctx.Verify.Invariants.Concat(ctx.Verify.Temporals).Select(a => a.Predicate);
        foreach (var e in RuntimeExpressions(ctx.Spec).Concat(assertions))
        {
            Walk(e, x =>
            {
                switch (x)
                {
                    case LiteralExpr { Value: string s }: names.Add(s); break;
                    case IdentExpr id: names.Add(id.Name); break;
                    case MemberExpr mem: names.Add(mem.Member); break;
                    case CallExpr c when !IsValuePreservingBuiltin(c):
                        unsafeExpr = true;
                        break;
                }
            });
        }
        if (unsafeExpr || names.Overlaps(idSet)) return null;
        return ids!;
    }

    /// <summary>Builtins that only compute a number or boolean; any other call reaches the evaluator's string-joining fallback.</summary>
    private static bool IsValuePreservingBuiltin(CallExpr c) => (c.FuncName, c.Args.Count) switch
    {
        ("is_empty" or "non_empty" or "not_empty", _) => true,
        ("size" or "len" or "count" or "abs", 1) => true,
        ("min" or "max", 2) => true,
        _ => false
    };

    private static void Walk(Expr e, Action<Expr> visit)
    {
        visit(e);
        switch (e)
        {
            case MemberExpr m: Walk(m.Target, visit); break;
            case SetLiteralExpr s: foreach (var x in s.Elements) Walk(x, visit); break;
            case UnaryExpr u: Walk(u.Operand, visit); break;
            case BinaryExpr b: Walk(b.Left, visit); Walk(b.Right, visit); break;
            case CallExpr c: foreach (var x in c.Args) Walk(x, visit); break;
        }
    }

    internal static bool CallsRuntimeFunction(OrgSpec spec, string name)
    {
        bool found = false;
        foreach (var expression in RuntimeExpressions(spec))
        {
            Walk(expression, e => found |= e is CallExpr call && call.FuncName == name);
            if (found) return true;
        }
        return false;
    }

    private static IEnumerable<Expr> RuntimeExpressions(OrgSpec spec)
    {
        foreach (var a in spec.Actors)
        {
            foreach (var sf in a.StateFields) yield return sf.DefaultValue;
            foreach (var h in a.Handlers)
                foreach (var e in StatementExpressions(h.Body)) yield return e;
        }
        foreach (var d in spec.Decisions)
        {
            foreach (var r in d.Rows) { yield return r.Condition; yield return r.Result; }
            if (d.Utility is not null)
            {
                foreach (var c in d.Utility.HardConstraints) yield return c;
                foreach (var t in d.Utility.Terms) yield return t.ValueExpr;
            }
        }
        foreach (var f in spec.ExternFunctions)
            if (f.Ensures is not null) yield return f.Ensures;
    }

    private static IEnumerable<Expr> StatementExpressions(IReadOnlyList<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt r: yield return r.Condition; break;
                case StashUntilStmt su: yield return su.Condition; break;
                case AssignStmt a: yield return a.Value; break;
                case LetJudgeStmt lj: foreach (var x in lj.Args) yield return x; break;
                case LetDecideStmt ld: foreach (var x in ld.Args) yield return x; break;
                case LetExternStmt le: foreach (var x in le.Args) yield return x; break;
                case LetCallStmt lc: foreach (var x in lc.Args) yield return x; break;
                case AppendMemoryStmt am: yield return am.EntryExpr; break;
                case CurateMemoryStmt cm: yield return cm.EntryExpr; break;
                case EmitStmt em: foreach (var x in em.Args) yield return x; break;
                case RequestApprovalStmt ra: yield return ra.RolesExpr; yield return ra.PayloadHashExpr; break;
                case IfStmt ifs:
                    yield return ifs.Condition;
                    foreach (var x in StatementExpressions(ifs.ThenBranch)) yield return x;
                    foreach (var x in StatementExpressions(ifs.ElseBranch)) yield return x;
                    break;
            }
        }
    }

    /// <summary>
    /// Ample-set partial-order reduction across correlation keys, for safety checking only.
    ///
    /// It applies when the model splits into one component per key: every actor is keyed by the same field K, every
    /// message carries K as its first field, actor emits copy K from the inbound message or key, agents pin it, and no
    /// global counter couples the keys (no `__global__` property, no budget with priced actor tools, no reentrant turns).
    /// In a state it may then explore only the steps of one key k, provided that (C1) none of them is an agent step, a
    /// world input or an approval, key k has no pending approval and no world input it could still receive, and every
    /// one leaves the number of pending messages unchanged (so nothing another key does can enable, disable or change the
    /// outcome of these steps, or vice versa), and (C3) none of them closes a cycle (no successor already visited).
    /// Because invariants are checked per actor instance and each instance belongs to one key, every per-instance state
    /// (and so every invariant violation, coverage fact and vacuity antecedent) reachable in the full graph is reached.
    /// </summary>
    private sealed class PartialOrderReduction
    {
        public required string KeyField { get; init; }

        public static PartialOrderReduction? TryCreate(CheckerContext ctx)
        {
            var spec = ctx.Spec;
            if (ctx.Verify.Temporals.Count > 0) return null;
            if (ctx.Verify.Invariants.Any(i => i.TargetCollection == "__global__")) return null;
            if (spec.Actors.Count == 0 || spec.Actors.Any(a => a.KeyBy is null || a.IsReentrant || a.Handlers.Any(h => h.IsReentrant))) return null;
            var key = spec.Actors[0].KeyBy!.Name;
            if (spec.Actors.Any(a => a.KeyBy!.Name != key)) return null;
            if (spec.Messages.Any(m => m.Fields.Count == 0 || m.Fields[0].Name != key || m.Fields[0].TypeName != "Id")) return null;
            if (spec.Agents.Count > 0 && !ctx.PinAgentKeys) return null;
            if (spec.Budgets.Count > 0 && spec.Tools.Any(t => t.CostUsd > 0)) return null;

            var actorNames = spec.Actors.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var actor in spec.Actors)
            {
                foreach (var h in actor.Handlers)
                {
                    // The key copies below are only checked syntactically, so neither name may be rebound in the handler.
                    if (Bindings(h.Body).Any(b => b == key || b == h.ParamName)) return null;
                    foreach (var em in Emits(h.Body))
                    {
                        if (em.Targets.All(t => t == "External")) continue;
                        if (!ctx.Msgs.TryGetValue(em.MsgType, out var md)) return null;
                        int ki = md.Fields.ToList().FindIndex(f => f.Name == key);
                        if (ki < 0 || ki >= em.Args.Count) return null;
                        bool copiesKey = em.Args[ki] switch
                        {
                            IdentExpr id => id.Name == key,
                            MemberExpr { Target: IdentExpr p, Member: var m } => p.Name == h.ParamName && m == key && h.HandlerKind == "message",
                            _ => false
                        };
                        if (!copiesKey) return null;
                    }
                }
            }
            return new PartialOrderReduction { KeyField = key };
        }

        private static IEnumerable<string> Bindings(IReadOnlyList<ActorStmt> stmts)
        {
            foreach (var s in stmts)
            {
                switch (s)
                {
                    case AssignStmt a: yield return a.TargetField; break;
                    case LetJudgeStmt lj: yield return lj.VarName; break;
                    case LetDecideStmt ld: yield return ld.VarName; break;
                    case LetExternStmt le: yield return le.VarName; break;
                    case LetCallStmt { VarName: { } v }: yield return v; break;
                    case IfStmt ifs:
                        foreach (var x in Bindings(ifs.ThenBranch)) yield return x;
                        foreach (var x in Bindings(ifs.ElseBranch)) yield return x;
                        break;
                }
            }
        }

        private static IEnumerable<EmitStmt> Emits(IReadOnlyList<ActorStmt> stmts)
        {
            foreach (var s in stmts)
            {
                if (s is EmitStmt em) yield return em;
                if (s is IfStmt ifs)
                {
                    foreach (var x in Emits(ifs.ThenBranch)) yield return x;
                    foreach (var x in Emits(ifs.ElseBranch)) yield return x;
                }
            }
        }

        private string? ComponentOf(TraceEvent ev) => ev switch
        {
            ActorTurnEvent t => t.Key,
            ActorResumeEvent r => r.Key,
            TickEvent t => t.Key,
            WorldInputEvent w => w.Message.Payload.GetValueOrDefault(KeyField)?.ToString(),
            AgentEmitEvent a => a.Inbound.Payload.GetValueOrDefault(KeyField)?.ToString(),
            AgentEscalateEvent a => a.Inbound.Payload.GetValueOrDefault(KeyField)?.ToString(),
            ApprovalEvent a => a.Key,
            _ => null
        };

        /// <summary>The ample subset of <paramref name="successors"/> to explore, or null to explore all of them.</summary>
        public HashSet<Successor>? Select(CheckerContext ctx, ReductionPlan plan, WorldState curr, List<Successor> successors, StateGraph graph, StringBuilder sb)
        {
            var groups = new Dictionary<string, List<Successor>>(StringComparer.Ordinal);
            foreach (var s in successors)
            {
                var c = ComponentOf(s.Event);
                if (c is null) return null;
                if (!groups.TryGetValue(c, out var g)) groups[c] = g = [];
                g.Add(s);
            }
            if (groups.Count < 2) return null;

            int pending = curr.PendingCount;
            foreach (var (k, group) in groups.OrderBy(g => g.Value.Count).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                if (group.Any(s => s.Event is AgentEmitEvent or AgentEscalateEvent or WorldInputEvent or ApprovalEvent)) continue;
                if (group.Any(s => s.Next.PendingCount != pending)) continue;
                if (curr.Approvals.Any(a => a.Key == k)) continue;
                if (WorldInputStillPossible(ctx, curr, k)) continue;
                if (group.Any(s => graph.Index.ContainsKey(Fingerprint(ctx, plan, s.Next, sb)))) continue;
                return new HashSet<Successor>(group, ReferenceEqualityComparer.Instance);
            }
            return null;
        }

        private bool WorldInputStillPossible(CheckerContext ctx, WorldState curr, string k)
        {
            var firedPerGroup = new Dictionary<(int, string), int>();
            foreach (var f in curr.FiredWorldInputs)
                firedPerGroup[(f.Ext, f.Group)] = firedPerGroup.GetValueOrDefault((f.Ext, f.Group)) + 1;
            for (int ei = 0; ei < ctx.Verify.ExternalEmits.Count; ei++)
            {
                if (!ctx.WorldCandidates.TryGetValue(ei, out var candidates)) return true;
                foreach (var (payload, group, fired) in candidates)
                {
                    if (payload.GetValueOrDefault(KeyField)?.ToString() != k) continue;
                    if (!curr.FiredWorldInputs.Contains(fired) && firedPerGroup.GetValueOrDefault((ei, group)) < ctx.MaxWorldPerKey)
                        return true;
                }
            }
            return false;
        }
    }
}
