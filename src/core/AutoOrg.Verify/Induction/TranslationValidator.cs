using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// Per-spec translation validation of the induction encoding. For each handler an unbounded proof depends on, it runs
/// real <see cref="OrgStepKernel"/> turns on concrete pre-states, payloads, decision tunings and effect results
/// (random and boundary values, plus inputs taken from SMT models that reach each branch, emit, abort and effect of the
/// encoding), then asks the solver whether the encoding of the same handler admits the kernel's outcome on exactly those
/// inputs: the same branch decisions, effect requests, post-state and emitted messages, or an unmodelled (untrusted)
/// execution. A committed kernel turn the encoding cannot produce is a mismatch: the proof may be unsound for this spec.
/// <para>
/// Rolled-back turns (failed `require`, evaluation errors, stashes, contract violations) leave the committed state
/// unchanged, so they cannot refute a state proof and are only counted. This is sampling evidence, not a proof: an
/// encoder bug on inputs no sample reaches goes unnoticed.
/// </para>
/// </summary>
internal sealed class TranslationValidator
{
    private const int MaxEffectsPerTurn = 32;

    private readonly OrgSpec _spec;
    private readonly SmtSession _session;
    private readonly bool _arrayMaps;
    private readonly int _samples;
    private readonly long _seed;
    private readonly Func<ActorDecl, ActorHandler, MsgDecl?> _messageDecl;
    private readonly Func<ActorDecl, ActorHandler, SVal, SVal, SymbolicEncoder, IEnumerable<string>> _payloadConstraints;
    private readonly Func<string, bool> _illTyped;
    private readonly List<string> _strings;
    private readonly List<int> _ints;
    private readonly List<double> _doubles;
    private readonly Dictionary<string, TunableExpr> _tunables = new(StringComparer.Ordinal);

    public TranslationValidator(OrgSpec spec, SmtSession session, bool arrayMaps, int samples, long seed,
        Func<ActorDecl, ActorHandler, MsgDecl?> messageDecl,
        Func<ActorDecl, ActorHandler, SVal, SVal, SymbolicEncoder, IEnumerable<string>> payloadConstraints,
        Func<string, bool> illTyped)
    {
        _spec = spec;
        _session = session;
        _arrayMaps = arrayMaps;
        _samples = samples;
        _seed = seed;
        _messageDecl = messageDecl;
        _payloadConstraints = payloadConstraints;
        _illTyped = illTyped;

        var strings = new SortedSet<string>(StringComparer.Ordinal) { "", "a", "b", "k1", "k2", "0", "1", "-1", "2.5", "NaN", "true", "False" };
        var ints = new SortedSet<int> { 0, 1, -1, 2, 100, -100, int.MaxValue, int.MinValue, int.MaxValue - 1, int.MinValue + 1 };
        var doubles = new SortedSet<double> { 0.0, 1.0, -1.0, 0.5, 1e-9, -1e-9, 1e300, -1e300, double.MaxValue, double.Epsilon, 2147483647.0, -2147483648.0, 2147483648.0 };
        foreach (var expr in SpecExprs(spec)) CollectLiterals(expr, strings, ints, doubles);
        foreach (var name in spec.Roles.Select(r => r.Name).Concat(spec.Enums.SelectMany(e => e.Values))) strings.Add(name);
        _strings = [.. strings.Take(48)];
        _ints = [.. ints];
        _doubles = [.. doubles];
        foreach (var dec in spec.Decisions)
        {
            var exprs = dec.Utility is not null
                ? dec.Utility.HardConstraints.Concat(dec.Utility.Terms.Select(t => t.ValueExpr))
                : dec.Rows.SelectMany(r => new[] { r.Condition, r.Result });
            int idx = 0;
            foreach (var t in exprs.SelectMany(ExprEvaluator.TunablesInEvaluationOrder))
                _tunables[$"{dec.Name}#{idx++}"] = t;
        }
    }

    /// <summary>The spec whose kernel runs the turns (default: the encoded spec).</summary>
    public OrgSpec? KernelSpec { get; init; }

    public TranslationValidationEvidence Validate(ActorDecl actor)
    {
        var tally = new Tally();
        for (int i = 0; i < actor.Handlers.Count; i++)
        {
            var name = $"{actor.Name} {Describe(actor.Handlers[i])}";
            try
            {
                ValidateHandler(actor, i, tally);
                tally.Handlers.Add(name);
            }
            catch (EncodingUnsupportedException ex)
            {
                tally.Unvalidated.Add($"{name} ({ex.Message})");
            }
        }
        return tally.ToEvidence(_seed);
    }

    public static long DefaultSeed(OrgSpec spec) => (long)(Fnv(spec.Name) & 0x7FFF_FFFF_FFFF_FFFF);

    private static string Describe(ActorHandler h) => h.HandlerKind == "message" ? $"on {h.MsgType}" : $"on {h.HandlerKind} {h.MsgType}";

    // ------------------------------------------------------------------------------------------ one handler

    private sealed class Harness
    {
        public required SmtScript Script { get; init; }
        public required SymbolicEncoder Encoder { get; init; }
        public required Dictionary<string, SVal> Pre { get; init; }
        public required SVal Key { get; init; }
        public required SVal Payload { get; init; }
        public required MsgDecl? Decl { get; init; }
        public required HandlerRun Run { get; init; }
        public required string Guard { get; init; }
        public required string Asm { get; init; }
        public required List<Dictionary<string, SVal>> Yields { get; init; }
        public required Dictionary<ActorStmt, BranchSite> Branches { get; init; }
    }

    private sealed record PlannedEffect(ActorStmt Statement, object? Value, Dictionary<string, object?>? Rebase);

    private sealed record SampleInput(
        Dictionary<string, object?> Pre,
        Dictionary<string, object?>? Payload,
        string Key,
        Dictionary<string, double> Tunables,
        IReadOnlyList<PlannedEffect>? Effects);

    private void ValidateHandler(ActorDecl actor, int index, Tally tally)
    {
        var h = actor.Handlers[index];
        var hs = BuildHarness(actor, h, index);
        _session.Reset(produceUnsatCores: false);
        _session.Send(hs.Script.Flush());
        var sanity = _session.CheckSat();
        if (sanity != SmtSat.Sat)
            throw new SmtSolverException($"translation validation: the {actor.Name} {Describe(h)} encoding is {sanity} with every input free.");

        var rng = new Random(unchecked((int)(Fnv($"{_seed}:{actor.Name}:{index}") ^ (Fnv($"{_seed}:{actor.Name}:{index}") >> 32))));
        var covered = new HashSet<(ActorStmt, bool)>(new StmtOutcomeComparer());
        for (int s = 0; s < _samples; s++)
            RunSample(actor, h, hs, RandomInput(actor, h, hs, rng), tally, covered, solverGenerated: false, rng);

        var atoms = hs.Run.Branches.SelectMany(b => new[] { (b.Statement, true, b.Holds), (b.Statement, false, b.Fails) }).ToList();
        int feasible = 0;
        int budget = _samples;
        foreach (var (stmt, outcome, term) in atoms)
        {
            if (covered.Contains((stmt, outcome))) { feasible++; continue; }
            if (budget-- <= 0) { feasible++; continue; }
            var (input, sat) = SolveFor(actor, hs, term, rng);
            if (sat != SmtSat.Unsat) feasible++;
            if (input is not null) RunSample(actor, h, hs, input, tally, covered, solverGenerated: true, rng);
        }
        var others = hs.Run.Emits.Select(e => e.PathCondition).Append(hs.Run.Aborts).Concat(hs.Run.ReplayInputs.Select(r => r.Path))
            .Where(t => t != "false").Distinct(StringComparer.Ordinal);
        foreach (var term in others)
        {
            if (budget-- <= 0) break;
            var (input, _) = SolveFor(actor, hs, term, rng);
            if (input is not null) RunSample(actor, h, hs, input, tally, covered, solverGenerated: true, rng);
        }
        tally.BranchesFeasible += feasible;
        tally.BranchesCovered += atoms.Count(a => covered.Contains((a.Item1, a.Item2)));
    }

    private Harness BuildHarness(ActorDecl actor, ActorHandler h, int index)
    {
        var script = new SmtScript();
        var enc = new SymbolicEncoder(_spec, script, _arrayMaps);
        var pre = enc.FreshState(actor, "tv.pre");
        var key = enc.Fresh(SSort.Str, "tv.key");
        var decl = _messageDecl(actor, h);
        var payload = enc.FreshPayload(decl, $"tv.h{index}.{h.ParamName}");
        var guard = script.Fresh("tv.guard", "Bool");
        var asm = script.Fresh("tv.asm", "Bool");
        foreach (var c in _payloadConstraints(actor, h, payload, key, enc))
            script.Assert($"(=> {asm} {c})");
        var yields = new List<Dictionary<string, SVal>>();
        var run = enc.RunHandler(actor, h, pre, key, payload, guard, $"tv.h{index}", k =>
        {
            var ys = enc.FreshState(actor, $"tv.h{index}.resume{k}");
            yields.Add(ys);
            return ys;
        }, _illTyped(h.MsgType), pruneAborts: false);
        if (yields.Count > 0 && yields.Count != run.ReplayInputs.Count)
            throw new EncodingUnsupportedException("suspension points do not line up with effect requests");
        var branches = new Dictionary<ActorStmt, BranchSite>(ReferenceEqualityComparer.Instance);
        foreach (var b in run.Branches) branches.TryAdd(b.Statement, b);
        return new Harness
        {
            Script = script, Encoder = enc, Pre = pre, Key = key, Payload = payload, Decl = decl, Run = run,
            Guard = guard, Asm = asm, Yields = yields, Branches = branches
        };
    }

    // ------------------------------------------------------------------------------------------ one sample

    private void RunSample(ActorDecl actor, ActorHandler h, Harness hs, SampleInput? input, Tally tally,
        HashSet<(ActorStmt, bool)> covered, bool solverGenerated, Random rng)
    {
        if (input is null) return;
        solverGenerated &= input.Effects is not null;
        bool reentrant = actor.IsReentrant || h.IsReentrant;
        var payload = input.Payload ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        if (hs.Decl is not null)
        {
            try { payload = OrgValueTypes.CoercePayload(payload, hs.Decl); }
            catch (OrgValueTypeException) { return; }
        }
        var entityKey = actor.KeyBy is null ? OrgStepKernel.SingletonKey
            : h.HandlerKind != "timer" && h.HandlerKind != "reminder" && hs.Decl?.Fields.Any(f => f.Name == actor.KeyBy.Name) == true
                ? OrgStepKernel.ResolveEntityKey(actor, payload)
                : input.Key;
        if (_spec.RoleTaskDecls.Any(t => t.Name == h.MsgType))
            payload = RoleTaskCodec.MaterializeResponsePayload(actor, entityKey,
                (string)payload["role"]!, (string)payload["principal"]!, (string)payload["hash"]!, payload);
        else if (h.HandlerKind == "role_task_timeout")
            payload = RoleTaskCodec.MaterializeTimeoutPayload(actor, entityKey,
                (string)payload["role"]!, (string)payload["task"]!, (string)payload["hash"]!);

        var kernelSpec = KernelSpec ?? _spec;
        var kernelActor = ReferenceEquals(kernelSpec, _spec) ? actor : kernelSpec.Actors.Single(a => a.Name == actor.Name);
        var kernelHandler = kernelActor.Handlers[Enumerable.Range(0, actor.Handlers.Count).First(i => ReferenceEquals(actor.Handlers[i], h))];
        var kernel = new OrgStepKernel(kernelSpec, input.Tunables.Count == 0 ? null : input.Tunables, enforceLocalInvariants: false);
        OrgStepKernel.TurnSession? turn = null;
        foreach (var sender in Senders(h, payload))
        {
            var env = new OrgEnvelope("tv-0", entityKey, sender, actor.Name, h.MsgType, payload);
            try
            {
                if (!ReferenceEquals(kernel.AuthorizeInboundRoute(kernelActor, env), kernelHandler)) continue;
            }
            catch (OrgAclDeniedException) { continue; }
            turn = kernel.BeginTurn(kernelActor, entityKey, new ActorInstanceState(CloneFields(input.Pre)), env);
            break;
        }
        if (turn is null) return;

        var observed = new List<(ActorStmt Stmt, bool Held)>();
        turn.ConditionObserver = (stmt, held, _) => observed.Add((stmt, held));
        // Rebase: the committed state a suspended turn resumes on (the latest rebase, else the pre-state).
        var effects = new List<(PreCommitEffect Effect, object? Value, Dictionary<string, object?> Rebase)>();
        var committedBasis = input.Pre;
        var plan = input.Effects;
        StepOutcome outcome;
        try
        {
            outcome = turn.Advance();
            while (outcome is NeedPreCommitEffect need)
            {
                if (effects.Count >= MaxEffectsPerTurn) return;
                int k = effects.Count;
                var planned = plan is not null && k < plan.Count && Matches(plan[k].Statement, need.Effect)
                    ? plan[k] : null;
                if (planned is null)
                {
                    plan = null;
                    solverGenerated = false;
                }
                var value = planned is not null ? planned.Value : RandomEffectValue(need.Effect, rng);
                Dictionary<string, object?>? rebase = null;
                if (reentrant)
                {
                    rebase = planned is not null ? planned.Rebase
                        : rng.Next(2) == 0 ? RandomState(actor, rng) : null;
                    if (rebase is not null)
                    {
                        turn.RebaseState(new ActorInstanceState(CloneFields(rebase)));
                        committedBasis = rebase;
                    }
                }
                effects.Add((need.Effect, SmtView(need.Effect, value), committedBasis));
                outcome = turn.Resume(need.ContinuationId, value);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException or KeyNotFoundException or ArgumentException)
        {
            return;
        }
        solverGenerated &= plan?.Count == effects.Count;
        foreach (var o in observed) covered.Add(o);

        _session.Send("(push 1)");
        try
        {
            var strs = new SampleStrings(hs.Script);
            var asserts = new StringBuilder();
            void Assert(string? term)
            {
                if (term is null or "true") return;
                asserts.Append("(assert ").Append(term).AppendLine(")");
            }

            foreach (var f in actor.StateFields)
                Assert(Eq(hs.Pre[f.Name], input.Pre.GetValueOrDefault(f.Name), strs));
            Assert(Eq(hs.Key, turn.EntityKey, strs));
            foreach (var (field, sval) in hs.Payload.Fields!)
                if (payload.TryGetValue(field, out var value)) Assert(Eq(sval, value, strs));
            foreach (var (name, sval) in hs.Encoder.DecisionTunables)
                Assert($"(= {sval.Term} {Smt.Num(input.Tunables.TryGetValue(name, out var tv) ? tv : _tunables.GetValueOrDefault(name)?.DefaultVal ?? 0)})");

            var committed = outcome as Committed;
            Assert($"(=> tv!eff {EffectMatch(_spec, actor, hs, effects, committed is not null, strs)})");
            Assert($"(=> tv!path {Smt.And(observed.Select(o => hs.Branches.TryGetValue(o.Stmt, out var b) ? (o.Held ? b.Holds : b.Fails) : "true").ToArray())})");
            if (committed is not null)
            {
                var post = Smt.And(actor.StateFields.Select(f =>
                    Eq(hs.Run.Final.Fields[f.Name], committed.NewState.Fields.GetValueOrDefault(f.Name), strs) ?? "true").ToArray());
                var emits = EmitMatch(hs.Run.Emits, committed.Outbox.OfType<EmitMessageOutbox>().ToList(), strs);
                var irreversible = IrreversibleMatch(hs.Run.Effects, committed.Outbox.OfType<InvokeIrreversibleToolOutbox>().ToList(), strs);
                Assert($"(=> tv!match {Smt.And(Smt.Not(hs.Run.Aborts), post, emits, irreversible)})");
            }
            // The proof claims nothing about unmodelled executions, so they agree with any kernel outcome.
            Assert($"(=> tv!any {Smt.Or(hs.Run.Untrusted, "(and tv!eff tv!path tv!match)")})");
            Assert($"(= tv!ok {Smt.Not(hs.Run.Aborts)})");
            _session.Send("(declare-const tv!eff Bool)\n(declare-const tv!path Bool)\n(declare-const tv!match Bool)\n(declare-const tv!ok Bool)\n(declare-const tv!any Bool)\n" +
                          strs.Declarations + asserts);

            switch (_session.CheckSat([hs.Asm]))
            {
                case SmtSat.Unsat: tally.OutsideAssumptions++; return;
                case SmtSat.Unknown: return;
            }
            tally.Samples++;
            if (solverGenerated) tally.SolverGenerated++;
            if (committed is null)
            {
                tally.RolledBack++;
                return;
            }
            var all = new List<string> { hs.Asm, hs.Guard, "tv!any" };
            switch (_session.CheckSat(all))
            {
                case SmtSat.Sat:
                    tally.Committed++;
                    if (hs.Run.Untrusted != "false" && _session.GetValues([hs.Run.Untrusted])[0].TryGetBool(out var u) && u &&
                        _session.CheckSat([.. all, $"(not {hs.Run.Untrusted})"]) == SmtSat.Unsat)
                        tally.Untrusted++;
                    return;
                case SmtSat.Unknown:
                    tally.Samples--;
                    return;
            }
            tally.Mismatches++;
            tally.FirstMismatch ??= DescribeMismatch(actor, h, hs, input, turn.EntityKey, payload, observed, committed);
        }
        finally
        {
            _session.Send("(pop 1)");
        }
    }

    private static IEnumerable<string> Senders(ActorHandler h, IReadOnlyDictionary<string, object?> payload)
    {
        if (payload.GetValueOrDefault("role") is string role && h.AllowedSources.Contains(role)) yield return role;
        foreach (var s in h.AllowedSources.Where(s => s != "*")) yield return s;
        if (h.AllowedSources.Contains("*")) yield return "tv-external";
    }

    private string DescribeMismatch(ActorDecl actor, ActorHandler h, Harness hs, SampleInput input, string key,
        IReadOnlyDictionary<string, object?> payload, List<(ActorStmt Stmt, bool Held)> observed, Committed committed)
    {
        string why;
        if (_session.CheckSat([hs.Asm, hs.Guard]) == SmtSat.Unsat)
            why = "the encoding excludes this input although the kernel commits it";
        else if (_session.CheckSat([hs.Asm, hs.Guard, "tv!eff"]) == SmtSat.Unsat)
            why = "the encoding cannot request the kernel's effects in order";
        else if (_session.CheckSat([hs.Asm, hs.Guard, "tv!eff", "tv!path"]) == SmtSat.Unsat)
            why = "the encoding cannot take the kernel's branches (" +
                  string.Join(", ", observed.Select(o => $"{o.Stmt.GetType().Name.Replace("Stmt", "")}={(o.Held ? "true" : "false")}")) + ")";
        else if (_session.CheckSat([hs.Asm, hs.Guard, "tv!eff", "tv!path", "tv!ok"]) != SmtSat.Sat)
            why = "the encoding aborts a turn the kernel commits";
        else
        {
            var encoded = actor.StateFields.Select(f => (f.Name, hs.Run.Final.Fields[f.Name]))
                .Where(f => f.Item2.Sort is SSort.Bool or SSort.Int or SSort.Real).ToList();
            var values = _session.GetValues(encoded.Select(f => f.Item2.Term).ToList());
            why = "post-state or emitted messages differ; kernel: " +
                  string.Join(", ", committed.NewState.Fields.Select(f => $"{f.Key}={Format(f.Value)}")) +
                  "; encoding (one model): " + string.Join(", ", encoded.Select((f, i) => $"{f.Name}={values[i].Render()}"));
        }
        return $"{actor.Name} {Describe(h)}: {why}. Inputs: key={Format(key)}; state {{{string.Join(", ", input.Pre.Select(f => $"{f.Key}={Format(f.Value)}"))}}}; " +
               $"message {{{string.Join(", ", payload.Select(f => $"{f.Key}={Format(f.Value)}"))}}}" +
               (input.Tunables.Count > 0 ? $"; tunables {{{string.Join(", ", input.Tunables.Select(t => $"{t.Key}={Format(t.Value)}"))}}}" : "");
    }

    // ------------------------------------------------------------------------------------------ outcome constraints

    private static string Sum(IReadOnlyList<string> terms) => terms.Count switch
    {
        0 => "0",
        1 => terms[0],
        _ => $"(+ {string.Join(" ", terms)})"
    };

    /// <summary>
    /// Symbolic execution visits both branches of every `if`, so the active effect requests, in encoding order, are the
    /// kernel's requests in execution order. The k-th active request must match the kernel's k-th request and result.
    /// </summary>
    private static string EffectMatch(OrgSpec spec, ActorDecl actor, Harness hs,
        List<(PreCommitEffect Effect, object? Value, Dictionary<string, object?> Rebase)> effects,
        bool committed, SampleStrings strs)
    {
        var parts = new List<string>();
        var counts = new List<string>();
        var inputs = hs.Run.ReplayInputs;
        for (int i = 0; i < inputs.Count; i++)
        {
            var rank = Sum(counts);
            var options = new List<string>();
            for (int j = 0; j < effects.Count; j++)
            {
                if (!Matches(inputs[i].Statement, effects[j].Effect)) continue;
                var conj = new List<string> { $"(= {rank} {j})" };
                if (inputs[i].Result is { } result) conj.Add(Eq(result, effects[j].Value, strs) ?? "true");
                if (inputs[i].Arguments is { } arguments) conj.Add(ArgumentsMatch(arguments, RequestArguments(spec, effects[j].Effect), strs));
                if (i < hs.Yields.Count)
                {
                    foreach (var f in actor.StateFields)
                        conj.Add(Eq(hs.Yields[i][f.Name], effects[j].Rebase.GetValueOrDefault(f.Name), strs) ?? "true");
                }
                options.Add(Smt.And([.. conj]));
            }
            if (!committed) options.Add($"(>= {rank} {effects.Count})");
            parts.Add(Smt.Implies(inputs[i].Path, Smt.Or(options)));
            counts.Add(Smt.Ite(inputs[i].Path, "1", "0"));
        }
        parts.Add(committed ? $"(= {Sum(counts)} {effects.Count})" : $"(>= {Sum(counts)} {effects.Count})");
        return Smt.And([.. parts]);
    }

    /// <summary>A request's arguments as the kernel evaluated them: judge evidence, or named arguments in declaration order.</summary>
    private static IReadOnlyList<object?> RequestArguments(OrgSpec spec, PreCommitEffect effect) => effect switch
    {
        EvalJudgeEffect j => j.Evidence,
        InvokeExternFnEffect e => Ordered(e.ExternDecl.Params, e.NamedArgs),
        InvokePreCommitToolEffect t => Ordered(spec.Tools.FirstOrDefault(x => x.Name == t.ToolName)?.OpDecls
            .FirstOrDefault(o => o.Name == t.OpName)?.Params ?? [], t.NamedArgs),
        _ => []
    };

    // OrgStepKernel.BindNamedArgs: the i-th argument is named after the i-th parameter, else `arg{i}`.
    private static List<object?> Ordered(IReadOnlyList<FieldDecl> parameters, IReadOnlyDictionary<string, object?> named)
    {
        var values = new List<object?>();
        for (int i = 0; named.TryGetValue(i < parameters.Count ? parameters[i].Name : $"arg{i}", out var v); i++) values.Add(v);
        return values;
    }

    private static string ArgumentsMatch(IReadOnlyList<SVal> encoded, IReadOnlyList<object?> actual, SampleStrings strs) =>
        encoded.Count != actual.Count ? "false"
            : Smt.And(encoded.Select((a, i) => Eq(a, actual[i], strs) ?? "true").ToArray());

    /// <summary>Committed irreversible calls are outbox intents, one per active call site, in execution order.</summary>
    private static string IrreversibleMatch(IReadOnlyList<EffectSite> sites, List<InvokeIrreversibleToolOutbox> outbox, SampleStrings strs)
    {
        var parts = new List<string>();
        var counts = new List<string>();
        foreach (var site in sites)
        {
            var rank = Sum(counts);
            var options = new List<string>();
            for (int j = 0; j < outbox.Count; j++)
                if (outbox[j].ToolName == site.Call.ToolName && outbox[j].OpName == site.Call.OpName)
                    options.Add(Smt.And($"(= {rank} {j})", ArgumentsMatch(site.Arguments, Ordered(site.Op.Params, outbox[j].NamedArgs), strs)));
            parts.Add(Smt.Implies(site.PathCondition, Smt.Or(options)));
            counts.Add(Smt.Ite(site.PathCondition, "1", "0"));
        }
        parts.Add($"(= {Sum(counts)} {outbox.Count})");
        return Smt.And([.. parts]);
    }

    private static bool Matches(ActorStmt stmt, PreCommitEffect effect) => (stmt, effect) switch
    {
        (LetJudgeStmt j, EvalJudgeEffect e) => j.JudgeName == e.JudgeName,
        (LetExternStmt f, InvokeExternFnEffect e) => f.ExternName == e.ExternDecl.Name,
        (LetCallStmt c, InvokePreCommitToolEffect e) => c.ToolName == e.ToolName && c.OpName == e.OpName,
        _ => false
    };

    /// <summary>Each active `emit` writes one outbox entry per target, consecutively, in execution order.</summary>
    private static string EmitMatch(IReadOnlyList<EmitSite> sites, List<EmitMessageOutbox> outbox, SampleStrings strs)
    {
        var parts = new List<string>();
        var widths = new List<string>();
        foreach (var site in sites)
        {
            var rank = Sum(widths);
            int width = site.Targets.Count;
            var options = new List<string>();
            for (int j = 0; j + width <= outbox.Count; j++)
            {
                var conj = new List<string> { $"(= {rank} {j})" };
                bool ok = true;
                for (int t = 0; t < width && ok; t++)
                {
                    var entry = outbox[j + t];
                    if (entry.MsgType != site.MsgType || entry.Target != site.Targets[t]) { ok = false; break; }
                    foreach (var (field, sval) in site.Payload)
                    {
                        if (sval.Sort == SSort.Unsupported) continue;
                        if (!entry.Payload.TryGetValue(field, out var kv)) { ok &= site.IllTyped is not null; continue; }
                        var eq = Eq(sval, kv, strs);
                        if (eq == "false" && site.IllTyped is not null) continue;
                        conj.Add(eq ?? "true");
                    }
                }
                if (ok) options.Add(Smt.And([.. conj]));
            }
            parts.Add(Smt.Implies(site.PathCondition, Smt.Or(options)));
            widths.Add(Smt.Ite(site.PathCondition, width.ToString(CultureInfo.InvariantCulture), "0"));
        }
        parts.Add($"(= {Sum(widths)} {outbox.Count})");
        return Smt.And([.. parts]);
    }

    /// <summary>`v == value` in SMT-LIB, "false" when the value cannot inhabit the sort, null when the value is not modelled.</summary>
    private static string? Eq(SVal v, object? value, SampleStrings strs)
    {
        switch (v.Sort)
        {
            case SSort.Unsupported:
                return null;
            case SSort.Bool:
                return value is bool b ? (b ? v.Term : Smt.Not(v.Term)) : "false";
            case SSort.Int:
                return value is int i ? $"(= {v.Term} {Smt.Int(i)})" : "false";
            case SSort.Real:
                return value switch
                {
                    int n => $"(= {v.Term} {Smt.Num(n)})",
                    double d => $"(= {v.Term} {Smt.Num(d)})",
                    float f => $"(= {v.Term} {Smt.Num(f)})",
                    decimal m => $"(= {v.Term} {Smt.Num((double)m)})",
                    _ => "false"
                };
            case SSort.Str:
                return value is string s ? $"(= {v.Term} {strs.Term(s)})" : "false";
            case SSort.Set:
                if (value is not IEnumerable<string> set) return "false";
                var items = set.Distinct(StringComparer.Ordinal).ToList();
                var arr = items.Aggregate(Smt.EmptySet, (acc, e) => $"(store {acc} {strs.Term(e)} true)");
                return $"(and (= {v.Term} {arr}) (= {v.Card} {Smt.Int(items.Count)}))";
            case SSort.Record:
                if (value is not IReadOnlyDictionary<string, object?> record) return "false";
                return Smt.And(v.Fields!.Select(f => record.TryGetValue(f.Key, out var fv) ? Eq(f.Value, fv, strs) ?? "true" : "false").ToArray());
            default:
                return null;
        }
    }

    /// <summary>Concrete strings that are not literals of the encoding: distinct constants with the same axioms literals get.</summary>
    private sealed class SampleStrings(SmtScript script)
    {
        private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
        private readonly StringBuilder _decls = new();
        public string Declarations => _decls.ToString();

        public string Term(string s)
        {
            if (script.Literals.TryGetValue(s, out var lit)) return lit;
            if (_names.TryGetValue(s, out var name)) return name;
            name = $"tv!s{_names.Count}";
            _decls.Append($"(declare-const {name} {Smt.StrSort})\n");
            foreach (var other in script.Literals.Values.Concat(_names.Values))
                _decls.Append($"(assert (not (= {name} {other})))\n");
            if (script.NumericStrings.Count > 0)
                _decls.Append(double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
                    ? $"(assert ({Smt.Parses} {name}))\n(assert (= ({Smt.Parsed} {name}) {Smt.Num(parsed)}))\n"
                    : $"(assert (not ({Smt.Parses} {name})))\n");
            if (script.UsesStringLength)
                _decls.Append($"(assert (= ({Smt.Length} {name}) {Smt.Int(s.Length)}))\n");
            _names[s] = name;
            return name;
        }
    }

    // ------------------------------------------------------------------------------------------ inputs

    private SampleInput RandomInput(ActorDecl actor, ActorHandler h, Harness hs, Random rng)
    {
        var initial = ActorInstanceState.CreateInitial(actor).Fields;
        var pre = rng.Next(5) == 0 ? CloneFields(initial) : RandomState(actor, rng);
        Dictionary<string, object?>? payload = null;
        if (hs.Decl is not null)
        {
            payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var f in hs.Decl.Fields) payload[f.Name] = Gen(PayloadSampleType(actor, f), rng, mayBeInt: false, finite: true);
            if (_spec.RoleTaskDecls.Any(rt => rt.Name == h.MsgType) && h.AllowedSources.Count > 0)
                payload["role"] = h.AllowedSources[rng.Next(h.AllowedSources.Count)];
        }
        var tunables = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (name, t) in _tunables)
            if (rng.Next(3) == 0)
                tunables[name] = rng.Next(3) switch { 0 => t.MinVal, 1 => t.MaxVal, _ => t.MinVal + rng.NextDouble() * (t.MaxVal - t.MinVal) };
        return new SampleInput(pre, payload, Pick(_strings, rng), tunables, null);
    }

    private static string PayloadSampleType(ActorDecl actor, FieldDecl field) =>
        actor.KeyBy is { } key && field.TypeName == SymbolicEncoder.RoleTaskRoutingKeyType
            ? key.TypeName
            : field.TypeName;

    private Dictionary<string, object?> RandomState(ActorDecl actor, Random rng)
    {
        var initial = ActorInstanceState.CreateInitial(actor).Fields;
        var state = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var f in actor.StateFields)
            state[f.Name] = rng.Next(6) == 0 ? CloneValue(initial.GetValueOrDefault(f.Name))
                : Gen(f.TypeName, rng, mayBeInt: initial.GetValueOrDefault(f.Name) is int, finite: rng.Next(8) != 0);
        return state;
    }

    private object? Gen(string typeName, Random rng, bool mayBeInt, bool finite)
    {
        var type = typeName.Trim();
        switch (type)
        {
            case "Int": return PickInt(rng);
            case "Int64": return (long)PickInt(rng) * (rng.Next(2) == 0 ? 1 : 4_000_000_000L);
            case "Bool": return rng.Next(2) == 0;
            case "Float" or "Double" or "Decimal":
                if (mayBeInt && rng.Next(2) == 0) return PickInt(rng);
                if (!finite && rng.Next(3) == 0) return rng.Next(3) switch { 0 => double.NaN, 1 => double.PositiveInfinity, _ => double.NegativeInfinity };
                return PickDouble(rng);
        }
        if (type.StartsWith("Set<", StringComparison.Ordinal))
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            for (int n = rng.Next(4); n > 0; n--) set.Add(Pick(_strings, rng));
            return set;
        }
        if (_spec.Enums.FirstOrDefault(e => e.Name == type) is { Values.Count: > 0 } en && rng.Next(4) != 0)
            return Pick(en.Values, rng);
        return Pick(_strings, rng);
    }

    private int PickInt(Random rng) => rng.Next(4) switch
    {
        0 => rng.Next(-5, 6),
        1 => rng.Next(int.MinValue, int.MaxValue),
        _ => Pick(_ints, rng)
    };

    private double PickDouble(Random rng) => rng.Next(4) switch
    {
        0 => Math.Round((rng.NextDouble() - 0.5) * 200, rng.Next(4)),
        1 => (rng.NextDouble() - 0.5) * Math.Pow(10, rng.Next(-12, 300)),
        _ => (rng.Next(2) == 0 ? 1 : -1) * Pick(_doubles, rng)
    };

    private static T Pick<T>(IReadOnlyList<T> items, Random rng) => items[rng.Next(items.Count)];

    private object? RandomEffectValue(PreCommitEffect effect, Random rng)
    {
        switch (effect)
        {
            case EvalJudgeEffect je when (je.JudgeDecl ?? _spec.Judges.FirstOrDefault(j => j.Name == je.JudgeName)) is { } judge:
                var record = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["status"] = rng.Next(3) == 0 ? Pick(_strings, rng) : "ok"
                };
                foreach (var q in judge.Questions)
                    record[q.Name] = q switch
                    {
                        NoulQuestion => Probability(rng),
                        ChoiceQuestion c => new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["value"] = c.Options.Count > 0 && rng.Next(4) != 0 ? Pick(c.Options.Keys.ToList(), rng) : Pick(_strings, rng),
                            ["confidence"] = Probability(rng)
                        },
                        ScoreQuestion => new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["score"] = rng.Next(3) == 0 ? PickDouble(rng) : (double)rng.Next(0, 11),
                            ["confidence"] = Probability(rng)
                        },
                        _ => null
                    };
                return record;
            case InvokeExternFnEffect ee:
                return Gen(ee.ExternDecl.ReturnType, rng, mayBeInt: false, finite: true);
            case InvokePreCommitToolEffect te:
                var op = _spec.Tools.FirstOrDefault(t => t.Name == te.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == te.OpName);
                return op is null ? null : Gen(op.ReturnType, rng, mayBeInt: false, finite: true);
            default:
                return null;
        }

        double Probability(Random r) => r.Next(4) switch { 0 => 0.0, 1 => 1.0, 2 => PickDouble(r), _ => Math.Round(r.NextDouble(), 3) };
    }

    /// <summary>The value a `let` binds after the kernel's return-type coercion.</summary>
    private object? SmtView(PreCommitEffect effect, object? value)
    {
        try
        {
            return effect switch
            {
                InvokeExternFnEffect ee => OrgValueTypes.Coerce(value, ee.ExternDecl.ReturnType),
                InvokePreCommitToolEffect te when _spec.Tools.FirstOrDefault(t => t.Name == te.ToolName)?.OpDecls
                    .FirstOrDefault(o => o.Name == te.OpName) is { } op => OrgValueTypes.Coerce(value, op.ReturnType),
                _ => value
            };
        }
        catch (Exception ex) when (ex is OrgValueTypeException or InvalidOperationException or FormatException or OverflowException)
        {
            return value;
        }
    }

    /// <summary>
    /// An input reaching <paramref name="target"/> on a trusted execution, read from an SMT model of the encoding with
    /// every input free. The concrete check afterwards decides agreement; the model only steers sampling.
    /// </summary>
    private (SampleInput? Input, SmtSat Sat) SolveFor(ActorDecl actor, Harness hs, string target, Random rng)
    {
        _session.Send("(push 1)");
        try
        {
            var sb = new StringBuilder();
            sb.Append("(assert ").Append(hs.Asm).AppendLine(")");
            sb.Append("(assert ").Append(hs.Guard).AppendLine(")");
            sb.Append("(assert ").Append(target).AppendLine(")");
            if (hs.Run.Untrusted != "false") sb.Append("(assert (not ").Append(hs.Run.Untrusted).AppendLine("))");
            _session.Send(sb.ToString());
            var sat = _session.CheckSat();
            if (sat != SmtSat.Sat) return (null, sat);

            var reader = new ModelReader(_session, hs.Script, rng);
            var initial = ActorInstanceState.CreateInitial(actor).Fields;
            var pre = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var f in actor.StateFields)
                pre[f.Name] = reader.Read(hs.Pre[f.Name], initial.GetValueOrDefault(f.Name) is int)
                              ?? Gen(f.TypeName, rng, initial.GetValueOrDefault(f.Name) is int, finite: true);
            Dictionary<string, object?>? payload = null;
            if (hs.Decl is not null)
            {
                payload = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var f in hs.Decl.Fields)
                    payload[f.Name] = hs.Payload.Fields!.TryGetValue(f.Name, out var sv) && reader.Read(sv, false) is { } v
                        ? v : Gen(PayloadSampleType(actor, f), rng, mayBeInt: false, finite: true);
            }
            var key = reader.Read(hs.Key, false) as string ?? Pick(_strings, rng);
            var tunables = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (name, sval) in hs.Encoder.DecisionTunables)
                if (reader.Read(sval, false) is double d && double.IsFinite(d)) tunables[name] = d;

            var effects = new List<PlannedEffect>();
            var active = _session.GetValues(hs.Run.ReplayInputs.Select(r => r.Path).ToList());
            for (int i = 0; i < hs.Run.ReplayInputs.Count; i++)
            {
                if (!active[i].TryGetBool(out var on) || !on) continue;
                var request = hs.Run.ReplayInputs[i];
                var value = request.Result is { } result ? reader.Read(result, false) : null;
                Dictionary<string, object?>? rebase = null;
                if (i < hs.Yields.Count)
                {
                    var ys = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var f in actor.StateFields)
                        ys[f.Name] = reader.Read(hs.Yields[i][f.Name], initial.GetValueOrDefault(f.Name) is int)
                                     ?? Gen(f.TypeName, rng, initial.GetValueOrDefault(f.Name) is int, finite: true);
                    rebase = ys;
                }
                effects.Add(new PlannedEffect(request.Statement, value, rebase));
            }
            return (new SampleInput(pre, payload, key, tunables, reader.Approximate ? null : effects), sat);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return (null, SmtSat.Unknown);
        }
        finally
        {
            _session.Send("(pop 1)");
        }
    }

    /// <summary>Concretizes model values: strings through the literal they equal (or a fresh distinct spelling).</summary>
    private sealed class ModelReader
    {
        private readonly SmtSession _session;
        private readonly SmtScript _script;
        private readonly Random _rng;
        private readonly Dictionary<string, string> _strings = new(StringComparer.Ordinal);
        private readonly HashSet<string> _used;
        public bool Approximate { get; private set; }

        public ModelReader(SmtSession session, SmtScript script, Random rng)
        {
            _session = session;
            _script = script;
            _rng = rng;
            var literals = script.Literals.ToList();
            var values = session.GetValues(literals.Select(l => l.Value).ToList());
            for (int i = 0; i < literals.Count; i++) _strings.TryAdd(values[i].ToString(), literals[i].Key);
            _used = [.. literals.Select(l => l.Key)];
        }

        public object? Read(SVal v, bool mayBeInt)
        {
            switch (v.Sort)
            {
                case SSort.Bool:
                    return _session.GetValues([v.Term])[0].TryGetBool(out var b) ? b : null;
                case SSort.Int:
                    return int.TryParse(_session.GetValues([v.Term])[0].Render(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
                case SSort.Real:
                {
                    var text = _session.GetValues([v.Term])[0].Render();
                    double d = text switch
                    {
                        "NaN" => double.NaN,
                        "+Infinity" => double.PositiveInfinity,
                        "-Infinity" => double.NegativeInfinity,
                        _ => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : double.NaN
                    };
                    if (mayBeInt && double.IsInteger(d) && d is >= int.MinValue and <= int.MaxValue && _rng.Next(2) == 0) return (int)d;
                    return d;
                }
                case SSort.Str:
                    return ReadString(v.Term);
                case SSort.Set:
                {
                    var lits = _script.Literals.ToList();
                    var members = _session.GetValues(lits.Select(l => $"(select {v.Term} {l.Value})").Append(v.Card!).ToList());
                    var set = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < lits.Count; i++)
                        if (members[i].TryGetBool(out var m) && m) set.Add(lits[i].Key);
                    Approximate |= !int.TryParse(members[^1].Render(), out var count) || count != set.Count;
                    return set;
                }
                case SSort.Record:
                    return v.Fields!.ToDictionary(f => f.Key, f => Read(f.Value, false), StringComparer.Ordinal);
                default:
                    return null;
            }
        }

        private string ReadString(string term)
        {
            var id = _session.GetValues([term])[0].ToString();
            if (_strings.TryGetValue(id, out var known)) return known;
            string? text = null;
            if (_script.NumericStrings.Count > 0)
            {
                var parse = _session.GetValues([$"({Smt.Parses} {term})", $"({Smt.Parsed} {term})"]);
                if (parse[0].TryGetBool(out var parses) && parses &&
                    double.TryParse(parse[1].Render(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                    text = number.ToString("R", CultureInfo.InvariantCulture);
            }
            if (text is null && _script.UsesStringLength &&
                int.TryParse(_session.GetValues([$"({Smt.Length} {term})"])[0].Render(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length)
                && length is > 0 and <= ValueDomains.MaxDerivedStringLength)
                text = ValueDomains.FreshStrings(length, _used).FirstOrDefault();
            text ??= $"tv{_strings.Count}";
            while (_used.Contains(text)) text += "_";
            _strings[id] = text;
            _used.Add(text);
            return text;
        }
    }

    // ------------------------------------------------------------------------------------------ helpers

    private sealed class Tally
    {
        public int Samples, Committed, RolledBack, SolverGenerated, Untrusted, OutsideAssumptions, BranchesCovered, BranchesFeasible, Mismatches;
        public string? FirstMismatch;
        public List<string> Handlers { get; } = [];
        public List<string> Unvalidated { get; } = [];

        public TranslationValidationEvidence ToEvidence(long seed) =>
            new(Samples, Committed, RolledBack, SolverGenerated, Untrusted, OutsideAssumptions, BranchesCovered, BranchesFeasible,
                Mismatches, seed, Handlers)
            {
                FirstMismatch = FirstMismatch,
                Unvalidated = Unvalidated.Count == 0 ? null : Unvalidated
            };
    }

    private sealed class StmtOutcomeComparer : IEqualityComparer<(ActorStmt, bool)>
    {
        public bool Equals((ActorStmt, bool) x, (ActorStmt, bool) y) => ReferenceEquals(x.Item1, y.Item1) && x.Item2 == y.Item2;
        public int GetHashCode((ActorStmt, bool) obj) => HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Item1), obj.Item2);
    }

    private static Dictionary<string, object?> CloneFields(IReadOnlyDictionary<string, object?> fields)
        => fields.ToDictionary(f => f.Key, f => CloneValue(f.Value), StringComparer.Ordinal);

    private static object? CloneValue(object? v) => v is HashSet<string> hs ? new HashSet<string>(hs, StringComparer.Ordinal) : v;

    private static string Format(object? v) => v switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        bool b => b ? "true" : "false",
        IEnumerable<string> set => "{" + string.Join(", ", set.OrderBy(x => x, StringComparer.Ordinal).Select(x => "\"" + x + "\"")) + "}",
        IReadOnlyDictionary<string, object?> r => "{" + string.Join(", ", r.Select(f => $"{f.Key}: {Format(f.Value)}")) + "}",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    private static ulong Fnv(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (var c in s)
        {
            h ^= c;
            h *= 1099511628211UL;
        }
        return h;
    }

    private static IEnumerable<Expr> SpecExprs(OrgSpec spec)
    {
        foreach (var a in spec.Actors)
        {
            foreach (var f in a.StateFields) yield return f.DefaultValue;
            foreach (var h in a.Handlers)
                foreach (var e in StmtExprs(h.Body)) yield return e;
        }
        foreach (var d in spec.Decisions)
        {
            foreach (var r in d.Rows) { yield return r.Condition; yield return r.Result; }
            if (d.Utility is { } u)
                foreach (var e in u.HardConstraints.Concat(u.Terms.Select(t => t.ValueExpr))) yield return e;
        }
        foreach (var x in spec.ExternFunctions.Where(x => x.Ensures is not null)) yield return x.Ensures!;
        foreach (var v in spec.Verifications)
            foreach (var i in v.Invariants) yield return i.Predicate;
    }

    private static IEnumerable<Expr> StmtExprs(IReadOnlyList<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt r: yield return r.Condition; break;
                case StashUntilStmt su: yield return su.Condition; break;
                case AssignStmt a: yield return a.Value; break;
                case EmitStmt e: foreach (var x in e.Args) yield return x; break;
                case LetDecideStmt d: foreach (var x in d.Args) yield return x; break;
                case LetJudgeStmt j: foreach (var x in j.Args) yield return x; break;
                case LetExternStmt x: foreach (var y in x.Args) yield return y; break;
                case LetCallStmt c: foreach (var y in c.Args) yield return y; break;
                case IfStmt i:
                    yield return i.Condition;
                    foreach (var y in StmtExprs(i.ThenBranch).Concat(StmtExprs(i.ElseBranch))) yield return y;
                    break;
            }
        }
    }

    private static void CollectLiterals(Expr e, SortedSet<string> strings, SortedSet<int> ints, SortedSet<double> doubles)
    {
        switch (e)
        {
            case LiteralExpr { Value: string s }:
                strings.Add(s);
                break;
            case LiteralExpr { Value: int i }:
                ints.Add(i);
                ints.Add(unchecked(i + 1));
                ints.Add(unchecked(i - 1));
                break;
            case LiteralExpr { Value: double d } when double.IsFinite(d):
                doubles.Add(d);
                doubles.Add(d + 1e-9);
                doubles.Add(d - 1e-9);
                doubles.Add(Math.BitIncrement(d));
                break;
            case TunableExpr t:
                doubles.Add(t.DefaultVal);
                doubles.Add(t.MinVal);
                doubles.Add(t.MaxVal);
                break;
            case IdentExpr id:
                strings.Add(id.Name);
                break;
            case MemberExpr m: CollectLiterals(m.Target, strings, ints, doubles); break;
            case UnaryExpr u: CollectLiterals(u.Operand, strings, ints, doubles); break;
            case BinaryExpr b:
                CollectLiterals(b.Left, strings, ints, doubles);
                CollectLiterals(b.Right, strings, ints, doubles);
                break;
            case CallExpr c: foreach (var a in c.Args) CollectLiterals(a, strings, ints, doubles); break;
            case SetLiteralExpr s: foreach (var x in s.Elements) CollectLiterals(x, strings, ints, doubles); break;
        }
    }
}
