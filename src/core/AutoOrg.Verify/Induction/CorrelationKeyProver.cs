using System.Globalization;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// Induction over the closed system of one correlation key: the instances of the bound actors at key <c>k</c> plus the
/// pending envelopes those actors sent each other at <c>k</c>. A <see cref="KeyRelationDecl"/> holds in every reachable
/// state, for every key, if it holds on the field defaults with nothing in flight and every turn of a bound actor at
/// <c>k</c> preserves it (all payloads, all pre-states satisfying it and the proven per-actor invariants).
/// <para>
/// Pending envelopes are ghost state abstracted by the aggregates the claim reads: <c>in_flight(M)</c> (count) and
/// <c>in_flight(M.f)</c> (sum of an <c>Int</c> field) over envelopes of a tracked message <c>M</c> that a bound actor
/// committed to its outbox for a bound actor at <c>k</c> and that have not yet been delivered. The aggregates are
/// mathematical integers (SMT <c>Int</c>), so no count or sum is bounded.
/// </para>
/// <para>
/// Turns of other keys and of unbound actors cannot change key <c>k</c>'s aggregates, because the fragment requires every
/// handler of a tracked message on a bound actor to accept only bound actors, every tracked emit to a bound actor to carry
/// the emitter's own key in the receiver's <c>keyed_by</c> field (checked by the solver on every path), and every such
/// route to be authorized. Deliveries of untracked messages are arbitrary environment inputs routed to <c>k</c>.
/// A rolled-back delivery of a tracked message may be retained (a stutter) or discarded: the discard must also preserve
/// the claim. Anything outside this fragment is UNSUPPORTED, never proved. Soundness: specs/tla/proofs/KeyedRelationInduction.tla.
/// </para>
/// </summary>
internal sealed class CorrelationKeyProver(
    OrgSpec spec,
    KeyRelationDecl relation,
    SmtSession solver,
    bool arrayMaps,
    Func<ActorDecl, ActorHandler, MsgDecl?> messageDecl,
    Func<string, bool> illTyped,
    Func<string, IReadOnlyList<(string QuantVar, Expr Predicate)>> provenInvariants)
{
    private const string Rel = "__rel";
    private readonly Dictionary<string, MsgDecl> _messages = spec.Messages.GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    private Dictionary<string, ActorDecl> _group = new(StringComparer.Ordinal);
    // in_flight(M) and in_flight(M.f) terms the claim reads, keyed by "M" and "M.f".
    private readonly SortedDictionary<string, (string Message, string? Field)> _tracked = new(StringComparer.Ordinal);

    public InductionObligation Prove(string subject)
    {
        InductionObligation Result(InductionStatus status, string detail, CtiReport? cti = null, IReadOnlyList<ModelBinding>? initial = null) =>
            new("key_invariant", subject, status, detail, Cti: cti, InitialState: initial, Covers: [subject]);

        CheckFragment();
        var assumed = new List<string>();

        // Base case: every bound instance at its defaults, nothing in flight.
        {
            var script = new SmtScript();
            var enc = new SymbolicEncoder(spec, script, arrayMaps);
            var states = _group.Values.ToDictionary(a => a.Name, a => (IReadOnlyDictionary<string, SVal>)enc.InitialState(a), StringComparer.Ordinal);
            var zero = _tracked.Keys.ToDictionary(k => k, _ => "0", StringComparer.Ordinal);
            script.Assert(Smt.Not(Encode(enc, new Shadows(script), states, zero)));
            solver.Reset(produceUnsatCores: false);
            solver.Send(script.Flush());
            switch (solver.CheckSat())
            {
                case SmtSat.Sat:
                    var initial = _group.Values.SelectMany(a => ActorInstanceState.CreateInitial(a).Fields
                        .Select(f => new ModelBinding($"{Var(a.Name)}.{f.Key}", Format(f.Value)))).ToList();
                    return Result(InductionStatus.Violated, "Violated for a fresh key: every bound instance at its defaults with nothing in flight.", initial: initial);
                case SmtSat.Unknown:
                    return Result(InductionStatus.Unknown, "Solver returned unknown for the base case.");
            }
        }

        int handlers = 0;
        foreach (var actor in _group.Values)
        {
            for (int index = 0; index < actor.Handlers.Count; index++)
            {
                handlers++;
                if (CheckStep(actor, index, assumed) is { } failure)
                    return Result(failure.Status, failure.Detail, failure.Cti);
            }
        }
        var tracked = _tracked.Count == 0 ? "" : $" Ghost in-flight state: {string.Join(", ", _tracked.Keys.Select(k => $"in_flight({k})"))}.";
        var lemmas = assumed.Count == 0 ? "" : $" Used proven per-actor invariants of {string.Join(", ", assumed.Distinct(StringComparer.Ordinal))}.";
        return Result(InductionStatus.Proved,
            $"Inductive for every key: holds for fresh keys and {handlers} handler(s) of {string.Join(", ", _group.Keys)} preserve it " +
            $"for all payloads, interleavings and pending-message counts.{tracked}{lemmas}");
    }

    // ------------------------------------------------------------------------------------------ fragment

    private string Var(string actor) => relation.Binders.First(b => b.Actor == actor).Variable;

    private void CheckFragment()
    {
        if (spec.Migrations.Count != 0)
            throw new EncodingUnsupportedException("`migrate` blocks can rewrite bound instances outside any turn.");
        foreach (var b in relation.Binders)
        {
            var matches = spec.Actors.Where(a => a.Name == b.Actor).ToList();
            if (matches.Count != 1)
                throw new EncodingUnsupportedException($"'{b.Actor}' is not a uniquely declared actor.");
            var actor = matches[0];
            if (actor.KeyBy is not { TypeName: "Id" or "Str" } || actor.IsStateless || actor.Name == ExternalIngressGuard.ExternalTarget)
                throw new EncodingUnsupportedException($"{actor.Name}: bound actors must be stateful and `keyed_by` an Id or Str field.");
            if (actor.IsReentrant || actor.Handlers.Any(h => h.IsReentrant))
                throw new EncodingUnsupportedException($"{actor.Name}: reentrant turns are not supported by same-key induction.");
            if (actor.StateFields.Any(f => f.Name == actor.KeyBy.Name))
                throw new EncodingUnsupportedException($"{actor.Name}: a state field shadows the key field '{actor.KeyBy.Name}'.");
            _group[actor.Name] = actor;
        }
        CollectTracked(relation.Predicate);
        foreach (var (_, (message, _)) in _tracked)
        {
            foreach (var actor in _group.Values)
                foreach (var h in actor.Handlers.Where(h => h.MsgType == message))
                    if (h.HandlerKind != "message" || h.AllowedSources.Count == 0 || h.AllowedSources.Any(s => !_group.ContainsKey(s)))
                        throw new EncodingUnsupportedException(
                            $"{actor.Name} on {message}: a tracked message must only be accepted from bound actors ({string.Join(", ", _group.Keys)}).");
            var inputs = spec.Verifications.SelectMany(v => v.ExternalEmits)
                .Concat(spec.Worlds.SelectMany(w => w.Profiles).Select(p => new ExternalEmitSpec(p.ExternalName, p.MsgType, p.TargetActor)));
            foreach (var e in inputs.Where(e => e.MsgType == message && ExternalIngressGuard.IsInternalPrincipal(spec, e.ExternalName)))
                throw new EncodingUnsupportedException($"External input {e.ExternalName}:{e.MsgType} claims an internal sender name.");
        }
    }

    private void CollectTracked(Expr e)
    {
        switch (e)
        {
            case CallExpr { FuncName: KeyRelationDecl.InFlight } call:
                var (message, field) = InFlightTarget(call);
                _tracked[field is null ? message : $"{message}.{field}"] = (message, field);
                if (field is not null) _tracked[message] = (message, null); // a sum is constrained by its count
                break;
            case CallExpr c: foreach (var a in c.Args) CollectTracked(a); break;
            case BinaryExpr b: CollectTracked(b.Left); CollectTracked(b.Right); break;
            case UnaryExpr u: CollectTracked(u.Operand); break;
            case MemberExpr m: CollectTracked(m.Target); break;
            case SetLiteralExpr s: foreach (var x in s.Elements) CollectTracked(x); break;
        }
    }

    private (string Message, string? Field) InFlightTarget(CallExpr call)
    {
        var (message, field) = call.Args switch
        {
            [IdentExpr id] => (id.Name, (string?)null),
            [MemberExpr { Target: IdentExpr id, Member: var f }] => (id.Name, f),
            _ => throw new EncodingUnsupportedException("in_flight takes a message type `M` or an Int field `M.f`.")
        };
        if (!_messages.TryGetValue(message, out var decl))
            throw new EncodingUnsupportedException($"in_flight({message}): unknown message type.");
        if (field is not null && decl.Fields.All(f => f.Name != field || f.TypeName != "Int"))
            throw new EncodingUnsupportedException($"in_flight({message}.{field}): expected an Int field of {message}.");
        return (message, field);
    }

    /// <summary>
    /// Whether the runtime can roll back a turn of this handler for a reason the encoding's abort term does not capture
    /// (local invariant enforcement, effect contracts, decision/extern/tool/memory/role-task evaluation and type checks).
    /// </summary>
    private bool MayRollBackOutsideEncoding(ActorDecl actor, ActorHandler handler)
    {
        if (spec.Verifications.Any(v => v.Invariants.Any(i => i.TargetCollection == actor.Name) || v.EffectList.Count > 0)) return true;
        static bool Modelled(IEnumerable<ActorStmt> stmts) => stmts.All(s => s switch
        {
            RequireStmt or AssignStmt or EmitStmt or LetJudgeStmt or StashUntilStmt or EscalateStmt
                or ScheduleTimerStmt or CancelTimerStmt or ScheduleReminderStmt or CancelReminderStmt => true,
            IfStmt i => Modelled(i.ThenBranch) && Modelled(i.ElseBranch),
            _ => false
        });
        return !Modelled(handler.Body);
    }

    /// <summary>Statements whose encoding assumes a condition (excluding inputs) instead of modelling the rollback.</summary>
    private bool Prunes(IEnumerable<ActorStmt> stmts) => stmts.Any(s => s switch
    {
        StashUntilStmt => true,
        LetExternStmt e => spec.ExternFunctions.FirstOrDefault(f => f.Name == e.ExternName)?.Ensures is not null,
        LetCallStmt { VarName: not null } c => spec.Tools.FirstOrDefault(t => t.Name == c.ToolName)?.Effect == EffectKind.ExternalIrreversible,
        IfStmt i => Prunes(i.ThenBranch) || Prunes(i.ElseBranch),
        _ => false
    });

    // ------------------------------------------------------------------------------------------ step case

    private sealed record Failure(InductionStatus Status, string Detail, CtiReport? Cti = null);

    private sealed class Hypotheses
    {
        public required SmtScript Script { get; init; }
        public required SymbolicEncoder Encoder { get; init; }
        public required SVal Key { get; init; }
        public required Dictionary<string, IReadOnlyDictionary<string, SVal>> Pre { get; init; }
        public required Dictionary<string, string> Counts { get; init; }
        public required SVal Payload { get; init; }
        public required Shadows Ints { get; init; }
        /// <summary>The aggregates after the delivered envelope leaves the in-flight set (consumed or discarded).</summary>
        public required Dictionary<string, string> Consumed { get; init; }
    }

    /// <summary>
    /// A pre-state of key <c>k</c> satisfying the relation and the proven per-actor invariants, and a message routed to
    /// <c>actor</c> at <c>k</c>. Delivering a tracked message removes one envelope of that type from the in-flight set.
    /// </summary>
    private Hypotheses Assume(ActorDecl actor, ActorHandler h, bool consumes, List<string> assumed)
    {
        var script = new SmtScript();
        var enc = new SymbolicEncoder(spec, script, arrayMaps);
        var ints = new Shadows(script);
        var key = enc.Fresh(SSort.Str, "key");
        var pre = _group.Values.ToDictionary(a => a.Name, a => (IReadOnlyDictionary<string, SVal>)enc.FreshState(a, $"{Var(a.Name)}.pre"), StringComparer.Ordinal);
        var counts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (term, (_, field)) in _tracked)
        {
            counts[term] = script.Fresh($"in_flight.{term}", "Int");
            if (field is null) script.Assert($"(>= {counts[term]} 0)");
        }
        // An empty sum is zero; each envelope contributes one Int32.
        void Bounded(string sum, string n)
        {
            script.Assert($"(=> (= {n} 0) (= {sum} 0))");
            script.Assert($"(>= {sum} (* (- 2147483648) {n}))");
            script.Assert($"(<= {sum} (* 2147483647 {n}))");
        }
        foreach (var (term, (message, field)) in _tracked.Where(t => t.Value.Field is not null))
            Bounded(counts[term], counts[message]);

        foreach (var a in _group.Values)
            foreach (var (quantVar, predicate) in provenInvariants(a.Name))
            {
                try
                {
                    script.Assert(enc.EncodeStatePredicate(predicate, quantVar, pre[a.Name]));
                    assumed.Add(a.Name);
                }
                catch (EncodingUnsupportedException) { }
            }
        script.Assert(Encode(enc, ints, pre, counts));

        var payload = enc.FreshPayload(messageDecl(actor, h), $"msg.{h.ParamName}");
        if (h.HandlerKind is not ("timer" or "reminder") &&
            payload.Fields!.TryGetValue(actor.KeyBy!.Name, out var routed) && routed.Sort == SSort.Str)
            script.Assert($"(= {routed.Term} {key.Term})");

        var consumed = new Dictionary<string, string>(counts, StringComparer.Ordinal);
        if (consumes)
        {
            script.Assert($"(>= {counts[h.MsgType]} 1)");
            consumed[h.MsgType] = $"(- {counts[h.MsgType]} 1)";
            foreach (var (term, (_, field)) in _tracked.Where(t => t.Value.Message == h.MsgType && t.Value.Field is not null))
            {
                var delta = ints.Of(payload.Fields![field!]);
                consumed[term] = $"(- {counts[term]} {delta})";
                Bounded(consumed[term], consumed[h.MsgType]);
            }
        }
        return new Hypotheses { Script = script, Encoder = enc, Key = key, Pre = pre, Counts = counts, Payload = payload, Ints = ints, Consumed = consumed };
    }

    private Failure? CheckStep(ActorDecl actor, int index, List<string> assumed)
    {
        var h = actor.Handlers[index];
        var name = $"{actor.Name} {(h.HandlerKind == "message" ? $"on {h.MsgType}" : $"on {h.HandlerKind} {h.MsgType}")}";
        bool consumes = h.HandlerKind == "message" && _tracked.ContainsKey(h.MsgType);
        var hyp = Assume(actor, h, consumes, assumed);
        var (script, enc, key, pre) = (hyp.Script, hyp.Encoder, hyp.Key, hyp.Pre);
        var run = enc.RunHandler(actor, h, pre[actor.Name], key, hyp.Payload, "true", "turn", null, illTyped(h.MsgType), pruneAborts: false);

        var post = new Dictionary<string, string>(hyp.Consumed, StringComparer.Ordinal);
        foreach (var (term, (message, field)) in _tracked)
            foreach (var site in run.Emits.Where(e => e.MsgType == message))
            {
                int width = site.Targets.Count(_group.ContainsKey);
                if (width == 0) continue;
                if (site.IllTyped is { } why) throw new EncodingUnsupportedException($"{name}: {why}");
                var amount = field is null ? width.ToString(CultureInfo.InvariantCulture) : $"(* {width} {hyp.Ints.Of(site.Payload[field])})";
                post[term] = $"(+ {post[term]} {Smt.Ite(site.PathCondition, amount, "0")})";
            }

        // Tracked envelopes to bound actors must stay at this key and be deliverable.
        foreach (var site in run.Emits.Where(e => _tracked.ContainsKey(e.MsgType)))
        {
            foreach (var target in site.Targets.Where(_group.ContainsKey).Distinct(StringComparer.Ordinal))
            {
                var receiver = _group[target];
                if (!receiver.Handlers.Any(r => r.HandlerKind == "message" && r.MsgType == site.MsgType && r.AllowedSources.Contains(actor.Name)))
                    throw new EncodingUnsupportedException($"{name} -> {target}: tracked {site.MsgType} has no authorized route and would be dropped.");
                if (!site.Payload.TryGetValue(receiver.KeyBy!.Name, out var field) || field.Sort != SSort.Str)
                    throw new EncodingUnsupportedException($"{name} -> {target}: {site.MsgType} must carry {receiver.KeyBy.Name} as an Id or Str field.");
                var routing = Check(script, Smt.And(site.PathCondition, Smt.Not(run.Aborts), Smt.Not(run.Untrusted), $"(not (= {field.Term} {key.Term}))"), name);
                if (routing is SmtSat.Unknown) return new(InductionStatus.Unknown, $"{name}: solver returned unknown for the routing check.");
                if (routing is SmtSat.Sat)
                    throw new EncodingUnsupportedException($"{name} -> {target}: tracked {site.MsgType} may carry a different {receiver.KeyBy.Name} than the sender's key.");
            }
        }

        var after = new Dictionary<string, IReadOnlyDictionary<string, SVal>>(pre, StringComparer.Ordinal) { [actor.Name] = run.Final.Fields };
        bool mayRollBack = run.Aborts != "false" || MayRollBackOutsideEncoding(actor, h);
        // Without pruned paths the encoding excludes no input, so the discard check can share the step query.
        bool sharedDiscard = consumes && mayRollBack && !Prunes(h.Body);
        var discardBreaks = sharedDiscard
            ? Smt.And(MayRollBackOutsideEncoding(actor, h) ? "true" : run.Aborts, Smt.Not(Encode(enc, hyp.Ints, pre, hyp.Consumed)))
            : "false";
        var violation = Smt.Or(run.Untrusted, Smt.And(Smt.Not(run.Aborts), Smt.Not(Encode(enc, hyp.Ints, after, post))), discardBreaks);
        switch (Check(script, violation, name))
        {
            case SmtSat.Unknown:
                return new(InductionStatus.Unknown, $"Solver returned unknown for {name}.");
            case SmtSat.Sat:
                var values = solver.GetValues([run.Untrusted, discardBreaks]);
                bool unmodelled = values[0].TryGetBool(out var u) && u;
                bool discarded = !unmodelled && values[1].TryGetBool(out var d) && d;
                var reader = new Reader(solver, script);
                var postBindings = unmodelled ? []
                    : discarded ? reader.Ints(hyp.Consumed.Select(kv => ($"in_flight({kv.Key})", kv.Value)))
                    : reader.Bind($"{Var(actor.Name)}.", run.Final.Fields).Concat(reader.Ints(post.Select(kv => ($"in_flight({kv.Key})", kv.Value)))).ToList();
                var what = unmodelled ? "an execution the encoding does not model faithfully"
                    : discarded ? $"the turn rolls back, and discarding the delivered {h.MsgType} falsifies the relation"
                    : "a committed turn falsifies the relation";
                return new(InductionStatus.NotInductive,
                    $"Counterexample to induction at {name}: {what} (the pre-state satisfies the relation and every proven per-actor invariant). " +
                    "Strengthen the relation or add per-actor invariants that rule out the pre-state.",
                    Cti(reader, actor, h, hyp, postBindings));
        }

        // A rolled-back delivery may be discarded. The handler encoding prunes inputs (failed `stash_until`/`ensures`,
        // bound irreversible calls) that roll back rather than commit, so check the discard without it.
        if (!consumes || !mayRollBack || sharedDiscard) return null;
        var discard = Assume(actor, h, consumes, []);
        switch (Check(discard.Script, Smt.Not(Encode(discard.Encoder, discard.Ints, discard.Pre, discard.Consumed)), name))
        {
            case SmtSat.Unsat:
                return null;
            case SmtSat.Unknown:
                return new(InductionStatus.Unknown, $"Solver returned unknown for a rolled-back {name}.");
            default:
                var reader = new Reader(solver, discard.Script);
                return new(InductionStatus.NotInductive,
                    $"Counterexample to induction at {name}: the turn can roll back, and discarding the delivered {h.MsgType} falsifies the relation. " +
                    "Make the relation hold with one fewer envelope in flight, or keep the handler from rolling back.",
                    Cti(reader, actor, h, discard, reader.Ints(discard.Consumed.Select(kv => ($"in_flight({kv.Key})", kv.Value)))));
        }
    }

    /// <summary>
    /// Satisfiability of <paramref name="goal"/> under the hypotheses in <paramref name="script"/>. The hypotheses alone
    /// must be satisfiable (defense in depth): otherwise every UNSAT result would be vacuous.
    /// </summary>
    private SmtSat Check(SmtScript script, string goal, string name)
    {
        solver.Reset(produceUnsatCores: false);
        solver.Send(script.Snapshot());
        var sanity = solver.CheckSat();
        if (sanity != SmtSat.Sat)
            throw new SmtSolverException($"{name}: the step hypotheses are {sanity.ToString().ToLowerInvariant()} on their own; refusing to report a proof.");
        solver.Send($"(assert {goal})");
        return solver.CheckSat();
    }

    private CtiReport Cti(Reader reader, ActorDecl actor, ActorHandler h, Hypotheses hyp, IReadOnlyList<ModelBinding> post)
    {
        var pre = new List<ModelBinding>();
        foreach (var (a, fields) in hyp.Pre) pre.AddRange(reader.Bind($"{Var(a)}.", fields));
        pre.AddRange(reader.Ints(hyp.Counts.Select(kv => ($"in_flight({kv.Key})", kv.Value))));
        var message = reader.Bind($"{h.ParamName}.", hyp.Payload.Fields!);
        message.Insert(0, new ModelBinding(actor.KeyBy!.Name, reader.Str(hyp.Key.Term)));
        return new CtiReport($"{actor.Name} {(h.HandlerKind == "message" ? $"on {h.MsgType}" : $"on {h.HandlerKind} {h.MsgType}")}", pre, message, [], post);
    }

    // ------------------------------------------------------------------------------------------ the relation

    /// <summary>
    /// Mathematical values of `Int` values in one script. Leaves are signed 32-bit constants; arithmetic follows the
    /// shadow DAG (shared, so merges do not blow up), exact on non-aborting executions.
    /// </summary>
    private sealed class Shadows(SmtScript script)
    {
        private readonly Dictionary<IntShadow, string> _nodes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, string> _leaves = new(StringComparer.Ordinal);

        public string Of(SVal v) => v.Sort == SSort.Int
            ? Emit(IntShadow.Of(v))
            : throw new EncodingUnsupportedException("in_flight sums and linear comparisons require Int values");

        private string Emit(IntShadow s)
        {
            switch (s)
            {
                case IntShadow.Const c:
                    return c.Value < 0 ? $"(- {(-c.Value).ToString(CultureInfo.InvariantCulture)})" : c.Value.ToString(CultureInfo.InvariantCulture);
                case IntShadow.Leaf l:
                    if (!_leaves.TryGetValue(l.Bv, out var leaf))
                    {
                        leaf = script.Fresh("int", "Int");
                        script.Assert($"(= {leaf} (- (bv2nat {l.Bv}) (ite (bvslt {l.Bv} {Smt.Zero}) 4294967296 0)))");
                        // The inverse makes the conversion visibly injective (equal integers, equal bit-vectors).
                        script.Assert($"(= {l.Bv} ((_ int2bv 32) {leaf}))");
                        _leaves[l.Bv] = leaf;
                    }
                    return leaf;
            }
            if (_nodes.TryGetValue(s, out var name)) return name;
            var expr = s switch
            {
                IntShadow.Op o => $"({o.Operator} {Emit(o.Left)} {Emit(o.Right)})",
                IntShadow.Neg n => $"(ite (= {n.Bv} {Smt.Int(int.MinValue)}) (- 2147483648) (- {Emit(n.Operand)}))",
                IntShadow.Ite i => $"(ite {i.Condition} {Emit(i.Then)} {Emit(i.Else)})",
                _ => throw new EncodingUnsupportedException($"Int value shape {s.GetType().Name}")
            };
            return _nodes[s] = script.Define("int", "Int", expr);
        }
    }

    /// <summary>
    /// The relation over one key, as <see cref="ExprEvaluator"/> evaluates it (a failing subexpression falsifies it),
    /// except that comparisons mentioning <c>in_flight</c> are linear constraints over mathematical integers.
    /// </summary>
    private string Encode(SymbolicEncoder enc, Shadows ints, IReadOnlyDictionary<string, IReadOnlyDictionary<string, SVal>> states,
        IReadOnlyDictionary<string, string> counts)
    {
        var bindings = new Dictionary<string, SVal>(StringComparer.Ordinal);
        foreach (var b in relation.Binders) bindings[b.Variable] = SVal.Record(states[b.Actor]);
        var atoms = new List<string>();
        var rewritten = Rewrite(relation.Predicate, ints, states, counts, atoms);
        for (int i = 0; i < atoms.Count; i++) bindings[$"atom!{i}"] = SVal.Bool(atoms[i]);
        return enc.EncodeMessagePredicate(rewritten, Rel, SVal.Record(bindings));
    }

    private Expr Rewrite(Expr e, Shadows ints, IReadOnlyDictionary<string, IReadOnlyDictionary<string, SVal>> states,
        IReadOnlyDictionary<string, string> counts, List<string> atoms)
    {
        if (!MentionsInFlight(e))
            return Rebind(e);
        switch (e)
        {
            case BinaryExpr { Op: "&&" or "||" or "implies" } b:
                return b with { Left = Rewrite(b.Left, ints, states, counts, atoms), Right = Rewrite(b.Right, ints, states, counts, atoms) };
            case UnaryExpr { Op: "!" } u:
                return u with { Operand = Rewrite(u.Operand, ints, states, counts, atoms) };
            case BinaryExpr { Op: "<" or "<=" or ">" or ">=" or "==" or "!=" } cmp:
            {
                var (l, r) = (Linear(cmp.Left, ints, states, counts), Linear(cmp.Right, ints, states, counts));
                atoms.Add(cmp.Op switch
                {
                    "==" => $"(= {l} {r})",
                    "!=" => $"(not (= {l} {r}))",
                    var op => $"({op} {l} {r})"
                });
                return new MemberExpr(new IdentExpr(Rel), $"atom!{atoms.Count - 1}");
            }
            default:
                throw new EncodingUnsupportedException("in_flight may only appear in Int comparisons (<, <=, >, >=, ==, !=) combined with &&, ||, !, implies.");
        }
    }

    private string Linear(Expr e, Shadows ints, IReadOnlyDictionary<string, IReadOnlyDictionary<string, SVal>> states, IReadOnlyDictionary<string, string> counts)
    {
        switch (e)
        {
            case LiteralExpr { Value: int i }:
                return i < 0 ? $"(- {-(long)i})" : i.ToString(CultureInfo.InvariantCulture);
            case CallExpr { FuncName: KeyRelationDecl.InFlight } call:
                var (message, field) = InFlightTarget(call);
                return counts[field is null ? message : $"{message}.{field}"];
            case MemberExpr { Target: IdentExpr v, Member: var f } when relation.Binders.FirstOrDefault(b => b.Variable == v.Name) is { } b:
                if (!states[b.Actor].TryGetValue(f, out var value))
                    throw new EncodingUnsupportedException($"{b.Actor} has no state field '{f}'.");
                return ints.Of(value);
            case UnaryExpr { Op: "-" } u:
                return $"(- {Linear(u.Operand, ints, states, counts)})";
            case BinaryExpr { Op: "+" or "-" } b:
                return $"({b.Op} {Linear(b.Left, ints, states, counts)} {Linear(b.Right, ints, states, counts)})";
            default:
                throw new EncodingUnsupportedException(
                    $"'{AorgExprPrinter.Print(e)}' in an in_flight comparison: use Int literals, Int fields of bound actors, in_flight(...), +, - and unary -.");
        }
    }

    private static bool MentionsInFlight(Expr e) => e switch
    {
        CallExpr { FuncName: KeyRelationDecl.InFlight } => true,
        CallExpr c => c.Args.Any(MentionsInFlight),
        BinaryExpr b => MentionsInFlight(b.Left) || MentionsInFlight(b.Right),
        UnaryExpr u => MentionsInFlight(u.Operand),
        MemberExpr m => MentionsInFlight(m.Target),
        SetLiteralExpr s => s.Elements.Any(MentionsInFlight),
        _ => false
    };

    /// <summary>Binder variables become members of one record, so the encoder's single-binding predicate entry point applies.</summary>
    private Expr Rebind(Expr e) => e switch
    {
        IdentExpr id when relation.Binders.Any(b => b.Variable == id.Name) => new MemberExpr(new IdentExpr(Rel), id.Name),
        IdentExpr { Name: Rel } => throw new EncodingUnsupportedException($"'{Rel}' is reserved."),
        MemberExpr m => m with { Target = Rebind(m.Target) },
        UnaryExpr u => u with { Operand = Rebind(u.Operand) },
        BinaryExpr b => b with { Left = Rebind(b.Left), Right = Rebind(b.Right) },
        CallExpr c => c with { Args = c.Args.Select(Rebind).ToList() },
        SetLiteralExpr s => s with { Elements = s.Elements.Select(Rebind).ToList() },
        _ => e
    };

    // ------------------------------------------------------------------------------------------ CTI rendering

    private sealed class Reader(SmtSession solver, SmtScript script)
    {
        private Dictionary<string, string>? _literals;

        public List<ModelBinding> Bind(string prefix, IReadOnlyDictionary<string, SVal> fields)
        {
            var scalar = fields.Where(f => f.Value.Sort is SSort.Bool or SSort.Int or SSort.Real).ToList();
            var values = solver.GetValues(scalar.Select(f => f.Value.Term).ToList());
            var result = scalar.Select((f, i) => new ModelBinding(prefix + f.Key, values[i].Render())).ToList();
            result.AddRange(fields.Where(f => f.Value.Sort == SSort.Str).Select(f => new ModelBinding(prefix + f.Key, Str(f.Value.Term))));
            return result;
        }

        public List<ModelBinding> Ints(IEnumerable<(string Name, string Term)> terms)
        {
            var list = terms.ToList();
            var values = solver.GetValues(list.Select(t => t.Term).ToList());
            return list.Select((t, i) => new ModelBinding(t.Name, values[i].Render())).ToList();
        }

        public string Str(string term)
        {
            if (_literals is null)
            {
                var lits = script.Literals.ToList();
                var values = solver.GetValues(lits.Select(l => l.Value).ToList());
                _literals = new(StringComparer.Ordinal);
                for (int i = 0; i < lits.Count; i++) _literals.TryAdd(values[i].ToString(), lits[i].Key);
            }
            var v = solver.GetValues([term])[0].ToString();
            return _literals.TryGetValue(v, out var lit) ? "\"" + lit + "\"" : $"<string {v}>";
        }
    }

    private static string Format(object? v) => v switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        bool b => b ? "true" : "false",
        IEnumerable<string> set => "{" + string.Join(", ", set.OrderBy(x => x, StringComparer.Ordinal)) + "}",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };
}
