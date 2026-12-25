using System.Globalization;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// A concrete value the SMT encoding found relevant for one input: <paramref name="Origin"/> is a
/// <see cref="ValueDomains"/> key (`msg:Msg.field` or `state:Actor.field`), <paramref name="Source"/> says why.
/// </summary>
public sealed record HarvestedDomainValue(string Origin, object Value, string Source);

public sealed record DomainHarvest(bool SolverAvailable, string Solver, IReadOnlyList<HarvestedDomainValue> Values,
    IReadOnlyList<string> Notes, int Queries);

public sealed class DomainHarvestOptions
{
    /// <summary>Turns of each actor, from its initial state, that the boundary search unrolls.</summary>
    public int Depth { get; init; } = 2;
    /// <summary>Total boundary queries across the spec.</summary>
    public int MaxQueries { get; init; } = 240;
    public int TimeoutMs { get; init; } = 5_000;
    public SmtSolverInfo? Solver { get; init; }
    /// <summary>An existing proof report whose CTI and witness values are harvested too.</summary>
    public InductionReport? Report { get; init; }
}

public static partial class InductiveInvariantProver
{
    /// <summary>
    /// Harvests concrete numeric values that the symbolic encoding singles out, as candidate representatives for the
    /// bounded value domains: payloads (and pre-states) of counterexamples to induction, payloads of witness traces, and
    /// payloads that put each numeric comparison of a handler or invariant exactly on (or one step off) its boundary
    /// after up to <see cref="DomainHarvestOptions.Depth"/> turns from the initial state. Unlike the derived domains,
    /// these boundaries account for arithmetic, accumulated state and joint conditions. The values are hints, never
    /// evidence: they only ever add representatives to a bounded search.
    /// </summary>
    public static DomainHarvest HarvestDomainValues(OrgSpec spec, DomainHarvestOptions? options = null)
    {
        options ??= new DomainHarvestOptions();
        var values = new List<HarvestedDomainValue>();
        var notes = new List<string>();
        if (options.Report is { } report) ProverContext.HarvestReport(spec, report, values);

        var reason = "";
        var solver = options.Solver ?? SmtSolverLocator.Locate(out reason);
        if (solver is null)
        {
            notes.Add($"Boundary search skipped: no SMT solver. {reason}");
            return new(false, "unavailable", Dedupe(values), notes, 0);
        }

        using var ctx = new ProverContext(spec, new InductionOptions { TimeoutMs = options.TimeoutMs, Solver = solver }, solver);
        ctx.CollectIllTypedMessages();
        int budget = Math.Max(0, options.MaxQueries);
        foreach (var actor in spec.Actors)
        {
            if (budget == 0)
            {
                notes.Add($"Boundary search stopped after {options.MaxQueries} queries; later actors were not probed.");
                break;
            }
            var invariants = spec.Verifications.SelectMany(v => v.Invariants)
                .Where(i => i.TargetCollection == actor.Name)
                .Select(i => (i.QuantifierVar, i.Predicate))
                .ToList();
            budget -= ctx.ProbeBoundaries(actor, invariants, Math.Max(1, options.Depth), budget, values, notes);
        }
        return new(true, solver.Description, Dedupe(values), notes, ctx.Queries);
    }

    private static List<HarvestedDomainValue> Dedupe(List<HarvestedDomainValue> values)
    {
        var seen = new HashSet<(string, double)>();
        return values.Where(v => seen.Add((v.Origin, ExprEvaluator.ToDouble(v.Value)))).ToList();
    }

    private sealed partial class ProverContext
    {
        internal static void HarvestReport(OrgSpec spec, InductionReport report, List<HarvestedDomainValue> sink)
        {
            var handlers = spec.Actors
                .SelectMany(a => a.Handlers.Select(h => (Actor: a, Handler: h)))
                .ToLookup(x => Describe(x.Handler), StringComparer.Ordinal);
            foreach (var o in report.Obligations)
            {
                // Per-actor obligations are named `Actor.Invariant`.
                var actorHint = o.Kind == "invariant" ? o.Subject.Split('.', 2)[0] : null;
                if (o.Cti is { } cti)
                    Harvest(cti.Handler, cti.Message, cti.PreState, $"counterexample to induction for {o.Subject}");
                foreach (var step in o.Trace ?? [])
                    Harvest(step.Handler, step.Message, [], $"witness trace for {o.Subject}");

                void Harvest(string described, IReadOnlyList<ModelBinding> message, IReadOnlyList<ModelBinding> pre, string source)
                {
                    var matches = handlers[described].Where(x => actorHint is null || x.Actor.Name == actorHint).ToList();
                    foreach (var (actor, h) in matches)
                    {
                        foreach (var b in message)
                        {
                            var parts = b.Name.Split('.', 2);
                            if (parts.Length == 2 && parts[0] == h.ParamName && ParseNumber(b.Value) is { } n)
                                sink.Add(new($"msg:{h.MsgType}.{parts[1]}", n, source));
                        }
                        foreach (var b in pre)
                            if (actor.StateFields.Any(f => f.Name == b.Name) && ParseNumber(b.Value) is { } n)
                                sink.Add(new($"state:{actor.Name}.{b.Name}", n, source));
                    }
                }
            }
        }

        private static object? ParseNumber(string text)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
        }

        /// <summary>
        /// Unrolls <paramref name="depth"/> atomic turns of <paramref name="actor"/> from its initial state (like the
        /// bug-finding BMC) and, for every numeric comparison met along the way or in an invariant on a post-state, asks
        /// the solver for an execution that puts it on its boundary (`l == r`, then `l == r ± 1` or `± 0.01`). Payload
        /// values of every turn in a satisfying model are harvested. Returns the number of queries used.
        /// </summary>
        public int ProbeBoundaries(ActorDecl actor, IReadOnlyList<(string Var, Expr Predicate)> invariants, int depth, int budget,
            List<HarvestedDomainValue> sink, List<string> notes)
        {
            int used = 0;
            if (actor.Handlers.Count == 0 || budget <= 0) return 0;
            try
            {
                Session.Reset(produceUnsatCores: false);
                var script = new SmtScript();
                var enc = new SymbolicEncoder(spec, script, UseArrayMaps) { ExactUtilityScores = true };
                var key = enc.Fresh(SSort.Str, "key");
                var states = new List<Dictionary<string, SVal>> { enc.InitialState(actor) };
                var steps = new List<(string Sel, List<HandlerEnc?> Runs)>();
                var sites = new List<(int Step, ComparisonSite Site, string Where, ActorHandler? Handler, string? QuantVar)>();
                var relevance = new ProbeRelevance(spec, actor);
                int n = actor.Handlers.Count;
                for (int t = 1; t <= depth; t++)
                {
                    var sel = script.Fresh($"psel{t}", "Int");
                    script.Assert($"(and (>= {sel} (- 1)) (< {sel} {n}))");
                    var prev = states[^1];
                    var next = new Dictionary<string, SVal>(prev, StringComparer.Ordinal);
                    var runs = new List<HandlerEnc?>();
                    for (int i = 0; i < n; i++)
                    {
                        var h = actor.Handlers[i];
                        var guard = script.Define($"pg{t}_{i}", "Bool", $"(= {sel} {i})");
                        try
                        {
                            var payload = ShapePayload(actor, h, enc.FreshPayload(HandlerMessageDecl(actor, h), $"p{t}.h{i}.{h.ParamName}"));
                            if (actor.KeyBy is { } by && payload.Fields!.GetValueOrDefault(by.Name) is { Sort: SSort.Str } id)
                                script.Assert(Smt.Implies(guard, $"(= {key.Term} {id.Term})"));
                            foreach (var c in PayloadConstraints(actor, h, payload, key, enc))
                                script.Assert($"(=> {guard} {c})");
                            enc.ComparisonLog = [];
                            var run = enc.RunHandler(actor, h with { IsReentrant = false }, prev, key, payload, guard, $"p{t}h{i}", null, _illTyped.ContainsKey(h.MsgType));
                            script.Assert($"(=> {guard} (not {run.Untrusted}))");
                            sites.AddRange(enc.ComparisonLog.Select(s => (t, s, $"{actor.Name} {Describe(h)}", (ActorHandler?)h, (string?)null)));
                            runs.Add(new HandlerEnc { Index = i, Handler = h, Guard = guard, Payload = payload, Run = run });
                            foreach (var f in actor.StateFields)
                                next[f.Name] = enc.MergeVal(guard, run.Final.Fields[f.Name], next[f.Name], $"p{t}.{f.Name}");
                        }
                        catch (EncodingUnsupportedException)
                        {
                            // Not modelled: never select this handler in the boundary search.
                            script.Assert(Smt.Not(guard));
                            runs.Add(null);
                        }
                        finally { enc.ComparisonLog = null; }
                    }
                    states.Add(next);
                    steps.Add((sel, runs));
                }
                for (int t = 1; t <= depth; t++)
                {
                    foreach (var (v, predicate) in invariants)
                    {
                        enc.ComparisonLog = [];
                        try
                        {
                            enc.EncodeStatePredicate(predicate, v, states[t]);
                            sites.AddRange(enc.ComparisonLog.Select(s => (t, s, $"{actor.Name} invariant after turn {t}", (ActorHandler?)null, (string?)v)));
                        }
                        catch (EncodingUnsupportedException) { }
                        finally { enc.ComparisonLog = null; }
                    }
                }
                if (sites.Count == 0) return 0;
                Session.Send(script.Flush());

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (step, site, where, handler, quantVar) in sites)
                {
                    var relevant = relevance.For(handler, site.Expr, quantVar);
                    if (!seen.Add($"{site.Left}|{site.Right}|{site.Evaluated}")) continue;
                    // The solver would pick the tunable too; the derived domains already cut the field at every tunable value BFS tries.
                    if (ContainsTunable(site.Expr)) continue;
                    foreach (var shift in new[] { 0, 1, -1 })
                    {
                        if (used >= budget) return used;
                        var right = shift == 0 ? site.Right
                            : site.IsInt ? $"({(shift > 0 ? "bvadd" : "bvsub")} {site.Right} {Smt.Int(1)})"
                            : $"({(shift > 0 ? "fp.add" : "fp.sub")} RNE {site.Right} {Smt.Num(0.01)})";
                        var hit = site.IsInt ? $"(= {site.Left} {right})" : $"(fp.eq {site.Left} {right})";
                        var probe = script.Define("probe", "Bool", Smt.And(site.Evaluated, hit));
                        if (probe == "false") break;
                        Session.Send(script.Flush());
                        used++;
                        if (Session.CheckSat([probe]) != SmtSat.Sat) continue;
                        var text = AorgExprPrinter.Print(site.Expr);
                        var label = shift == 0 ? $"boundary of `{text}`" : $"next to the boundary of `{text}`";
                        Read(steps.Take(step).ToList(), $"{label} ({where}, turn {step})", sink, (h, field, isSiteStep) => relevant(h, field, isSiteStep && h == handler));
                    }
                }
            }
            catch (EncodingUnsupportedException ex)
            {
                notes.Add($"Boundary search skipped {actor.Name}: {ex.Message}");
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                notes.Add($"Boundary search for {actor.Name} stopped: solver error: {ex.Message}");
            }
            return used;
        }

        private static bool ContainsTunable(Expr e) => e switch
        {
            TunableExpr => true,
            MemberExpr m => ContainsTunable(m.Target),
            UnaryExpr u => ContainsTunable(u.Operand),
            BinaryExpr b => ContainsTunable(b.Left) || ContainsTunable(b.Right),
            CallExpr c => c.Args.Any(ContainsTunable),
            SetLiteralExpr set => set.Elements.Any(ContainsTunable),
            _ => false
        };

        /// <summary>Reads the payload values of the selected turns that <paramref name="relevant"/> accepts (handler, field, is the last turn).</summary>
        private void Read(List<(string Sel, List<HandlerEnc?> Runs)> steps, string source, List<HarvestedDomainValue> sink,
            Func<ActorHandler, string, bool, bool> relevant)
        {
            var sels = Session.GetValues(steps.Select(s => s.Sel).ToList());
            for (int t = 0; t < steps.Count; t++)
            {
                if (!int.TryParse(sels[t].Render(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var si) || si < 0) continue;
                if (steps[t].Runs[si] is not { } run) continue;
                bool last = t == steps.Count - 1;
                var fields = run.Payload.Fields!
                    .Where(f => f.Value.Sort is SSort.Int or SSort.Real && relevant(run.Handler, f.Key, last))
                    .ToList();
                if (fields.Count == 0) continue;
                var model = Session.GetValues(fields.Select(f => f.Value.Term).ToList());
                for (int i = 0; i < fields.Count; i++)
                {
                    object? value = fields[i].Value.Sort == SSort.Int
                        ? int.TryParse(model[i].Render(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv) ? iv : null
                        : double.TryParse(model[i].Render(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) && double.IsFinite(dv) ? dv : null;
                    if (value is not null)
                        sink.Add(new($"msg:{run.Handler.MsgType}.{fields[i].Key}", value, source));
                }
            }
        }
    }

    /// <summary>
    /// Which payload fields can matter for a comparison, so a boundary model's don't-care fields (arbitrary solver
    /// values) are not harvested. Per handler, a syntactic dataflow records which payload fields and state fields each
    /// local (at each program point) and state write depends on; a comparison depends on the fields it mentions in its own turn, and on the payload
    /// fields earlier turns wrote into the (transitively) mentioned state fields. Anything unresolved counts as relevant.
    /// </summary>
    private sealed class ProbeRelevance
    {
        private sealed class Deps
        {
            public HashSet<string> Payload { get; } = new(StringComparer.Ordinal);
            public HashSet<string> State { get; } = new(StringComparer.Ordinal);
            public bool AllPayload { get; set; }

            public void Merge(Deps other)
            {
                Payload.UnionWith(other.Payload);
                State.UnionWith(other.State);
                AllPayload |= other.AllPayload;
            }
        }

        // Deps stored in a locals map are never mutated, so snapshots can share them.
        private sealed class Flow
        {
            public Dictionary<string, Deps> Writes { get; } = new(StringComparer.Ordinal);
            /// <summary>Every expression of the handler body, with the locals in scope where it is evaluated.</summary>
            public Dictionary<Expr, Dictionary<string, Deps>> LocalsAt { get; } = new(ReferenceEqualityComparer.Instance);
            public List<LetDecideStmt> Decides { get; } = [];
        }

        private readonly HashSet<string> _state;
        private readonly Dictionary<ActorHandler, Flow> _flows = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, HashSet<string>> _stateFromState = new(StringComparer.Ordinal);
        private readonly List<(DecisionDecl Decision, HashSet<Expr> Exprs)> _decisions = [];

        public ProbeRelevance(OrgSpec spec, ActorDecl actor)
        {
            _state = actor.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var d in spec.Decisions)
            {
                var exprs = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
                foreach (var row in d.Rows) { Collect(row.Condition, exprs); Collect(row.Result, exprs); }
                foreach (var e in d.Utility?.HardConstraints ?? []) Collect(e, exprs);
                foreach (var t in d.Utility?.Terms ?? []) Collect(t.ValueExpr, exprs);
                _decisions.Add((d, exprs));
            }
            foreach (var h in actor.Handlers)
            {
                var flow = new Flow();
                Stmts(h.Body, h, flow, new Dictionary<string, Deps>(StringComparer.Ordinal));
                _flows[h] = flow;
            }
        }

        /// <summary>A predicate over (handler of a turn, payload field, is the comparison's own turn).</summary>
        public Func<ActorHandler, string, bool, bool> For(ActorHandler? handler, Expr comparison, string? quantVar)
        {
            Deps deps;
            if (handler is null) deps = Mentions(comparison, null, null, quantVar);
            else if (_flows[handler].LocalsAt.TryGetValue(comparison, out var locals)) deps = Mentions(comparison, locals, handler.ParamName, null);
            else if (DecisionDeps(_flows[handler], handler, comparison) is { } viaDecision) deps = viaDecision;
            else
            {
                // Evaluated outside the handler body (a decision row, an `ensures`): assume everything matters.
                deps = new Deps { AllPayload = true };
                deps.State.UnionWith(_state);
            }
            var states = new HashSet<string>(deps.State, StringComparer.Ordinal);
            var queue = new Queue<string>(states);
            while (queue.TryDequeue(out var s))
                foreach (var source in _stateFromState.GetValueOrDefault(s) ?? [])
                    if (states.Add(source)) queue.Enqueue(source);

            return (h, field, ownTurn) =>
            {
                if (ownTurn && (deps.AllPayload || deps.Payload.Contains(field))) return true;
                var writes = _flows.GetValueOrDefault(h)?.Writes;
                return writes is not null && states.Any(s => writes.TryGetValue(s, out var w) && (w.AllPayload || w.Payload.Contains(field)));
            };
        }

        /// <summary>A decision-row comparison depends on the arguments its handler passes for the parameters it mentions.</summary>
        private Deps? DecisionDeps(Flow flow, ActorHandler h, Expr comparison)
        {
            var decision = _decisions.FirstOrDefault(d => d.Exprs.Contains(comparison)).Decision;
            if (decision is null) return null;
            var calls = flow.Decides.Where(d => d.DecisionName == decision.Name).ToList();
            if (calls.Count == 0) return null;
            var mentioned = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
            Collect(comparison, names);
            foreach (var e in names)
                if (e is IdentExpr id) mentioned.Add(id.Name);
            var deps = new Deps();
            foreach (var call in calls)
                for (int i = 0; i < decision.Params.Count && i < call.Args.Count; i++)
                    if (mentioned.Contains(decision.Params[i].Name))
                        deps.Merge(Mentions(call.Args[i], flow.LocalsAt[call.Args[i]], h.ParamName, null));
            return deps;
        }

        /// <summary>Walks statements in order; returns the locals after them. Branches join by union (either may run).</summary>
        private Dictionary<string, Deps> Stmts(IReadOnlyList<ActorStmt> stmts, ActorHandler h, Flow flow, Dictionary<string, Deps> locals)
        {
            foreach (var stmt in stmts)
            {
                var here = new Dictionary<string, Deps>(locals, StringComparer.Ordinal);
                var exprs = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
                foreach (var e in TopExprs(stmt)) Collect(e, exprs);
                foreach (var e in exprs) flow.LocalsAt[e] = here;
                switch (stmt)
                {
                    case AssignStmt a:
                    {
                        var d = Mentions(a.Value, here, h.ParamName, null);
                        if (_state.Contains(a.TargetField))
                        {
                            if (!flow.Writes.TryGetValue(a.TargetField, out var w)) flow.Writes[a.TargetField] = w = new Deps();
                            w.Merge(d);
                            if (!_stateFromState.TryGetValue(a.TargetField, out var from)) _stateFromState[a.TargetField] = from = new(StringComparer.Ordinal);
                            from.UnionWith(d.State);
                        }
                        else locals[a.TargetField] = d;
                        break;
                    }
                    case LetJudgeStmt j: locals[j.VarName] = Union(j.Args, here, h); break;
                    case LetDecideStmt d:
                        locals[d.VarName] = Union(d.Args, here, h);
                        flow.Decides.Add(d);
                        break;
                    case LetExternStmt x: locals[x.VarName] = Union(x.Args, here, h); break;
                    case LetCallStmt { VarName: { } name } c: locals[name] = Union(c.Args, here, h); break;
                    case IfStmt i:
                    {
                        var then = Stmts(i.ThenBranch, h, flow, new Dictionary<string, Deps>(locals, StringComparer.Ordinal));
                        var other = Stmts(i.ElseBranch, h, flow, new Dictionary<string, Deps>(locals, StringComparer.Ordinal));
                        locals = new Dictionary<string, Deps>(StringComparer.Ordinal);
                        foreach (var name in then.Keys.Union(other.Keys))
                        {
                            var a = then.GetValueOrDefault(name);
                            var b = other.GetValueOrDefault(name);
                            if (ReferenceEquals(a, b)) { locals[name] = a!; continue; }
                            var joined = new Deps();
                            if (a is not null) joined.Merge(a);
                            if (b is not null) joined.Merge(b);
                            locals[name] = joined;
                        }
                        break;
                    }
                }
            }
            return locals;
        }

        private Deps Union(IEnumerable<Expr> args, Dictionary<string, Deps> locals, ActorHandler h)
        {
            var d = new Deps();
            foreach (var a in args) d.Merge(Mentions(a, locals, h.ParamName, null));
            return d;
        }

        private static IEnumerable<Expr> TopExprs(ActorStmt s) => s switch
        {
            RequireStmt r => [r.Condition],
            StashUntilStmt su => [su.Condition],
            AssignStmt a => [a.Value],
            LetJudgeStmt j => j.Args,
            LetDecideStmt ld => ld.Args,
            LetExternStmt le => le.Args,
            LetCallStmt lc => lc.Args,
            EmitStmt em => em.Args,
            AssignRoleTaskStmt rt => rt.Args.Append(rt.RolesExpr).Concat(rt.PayloadHashExpr is null ? [] : [rt.PayloadHashExpr]),
            IfStmt i => [i.Condition],
            AppendMemoryStmt am => [am.EntryExpr],
            CurateMemoryStmt cm => [cm.EntryExpr],
            _ => []
        };

        private static void Collect(Expr e, HashSet<Expr> into)
        {
            if (!into.Add(e)) return;
            foreach (var child in Children(e)) Collect(child, into);
        }

        private static IEnumerable<Expr> Children(Expr e) => e switch
        {
            MemberExpr m => [m.Target],
            UnaryExpr u => [u.Operand],
            BinaryExpr b => [b.Left, b.Right],
            CallExpr c => c.Args,
            SetLiteralExpr s => s.Elements,
            _ => []
        };

        private Deps Mentions(Expr e, Dictionary<string, Deps>? locals, string? param, string? quantVar)
        {
            var d = new Deps();
            void Walk(Expr x)
            {
                switch (x)
                {
                    case IdentExpr id:
                        if (locals?.TryGetValue(id.Name, out var local) == true) d.Merge(local);
                        else if (quantVar is null && _state.Contains(id.Name)) d.State.Add(id.Name);
                        else if (id.Name == param) d.AllPayload = true;
                        break;
                    case MemberExpr m:
                    {
                        var root = m;
                        while (root.Target is MemberExpr inner) root = inner;
                        if (root.Target is IdentExpr rid && rid.Name == param) d.Payload.Add(root.Member);
                        else if (root.Target is IdentExpr qid && qid.Name == quantVar) d.State.Add(root.Member);
                        else Walk(root.Target);
                        break;
                    }
                    default:
                        foreach (var child in Children(x)) Walk(child);
                        break;
                }
            }
            Walk(e);
            return d;
        }
    }
}
