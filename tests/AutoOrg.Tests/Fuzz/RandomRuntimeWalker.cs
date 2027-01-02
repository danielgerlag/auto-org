using System.Globalization;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests.Fuzz;

/// <summary>A concrete execution that broke a safety invariant (or hit a contract violation).</summary>
public sealed record RandomWalkViolation(string Property, IReadOnlyList<string> Trace)
{
    public override string ToString() => $"{Property} after:\n  " + string.Join("\n  ", Trace);
}

/// <summary>
/// False-pass oracle: random concrete executions of a spec on <see cref="OrgStepKernel"/>, with payloads, judge
/// outputs and extern/tool results drawn independently of <see cref="ValueDomains"/> (small and large numbers, the
/// spec's own literals and their neighbours, strings of many lengths; under `auto_domains: false` explicitly bounded
/// payload fields take only their listed values). It only takes steps the verified scope allows
/// (world inputs per key, mailbox size, `Id` universes, extern/tool bounds and `ensures`, tunables at the envelope points
/// the checkers sweep, `MaxSuspendedTurns`), so if the BFS checker passed a spec, no walk may break one of
/// its invariants (including correlation-cost ones). Reentrant turns may park at a pre-commit effect and later resume
/// rebased onto the latest state, as at runtime. Agents, approvals and ticks are never delivered: leaving them pending
/// is a valid prefix of a runtime execution, so the walks stay sound without modelling them.
/// </summary>
public static class RandomRuntimeWalker
{
    public static RandomWalkViolation? FindViolation(OrgSpec spec, VerifyDecl verify, int seed, int walks = 40, int maxSteps = 30)
    {
        var model = new Model(spec, verify);
        var rng = new Random(seed);
        for (int w = 0; w < walks; w++)
            if (new Walk(model, new Random(rng.Next())).Run(maxSteps) is { } v)
                return v;
        return null;
    }

    private sealed class Model
    {
        public OrgSpec Spec { get; }
        public VerifyDecl Verify { get; }
        public OrgStepKernel Kernel { get; }
        public Dictionary<string, ActorDecl> Actors { get; }
        public Dictionary<string, MsgDecl> Msgs { get; }
        public Dictionary<string, DecisionDecl> Decisions { get; }
        public int MaxMailbox { get; }
        public int MaxSuspendedTurns { get; }
        public int MaxWorldPerKey { get; }
        /// <summary>`auto_domains: false`: explicitly bounded fields only claim their listed values.</summary>
        public bool BoundsOnly { get; }
        public List<double> NumPool { get; } = [];
        public List<string> StrPool { get; } = [];

        public Model(OrgSpec spec, VerifyDecl verify)
        {
            Spec = spec;
            Verify = verify;
            Kernel = new OrgStepKernel(spec, enforceLocalInvariants: false);
            Actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
            Msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
            Decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
            MaxMailbox = Bound("MaxMailboxes", VerificationDefaults.MaxMailboxes);
            MaxSuspendedTurns = Bound("MaxSuspendedTurns", VerificationDefaults.MaxSuspendedTurns);
            MaxWorldPerKey = Bound(OrgModelChecker.MaxWorldInputsPerKeyBound, 2);
            BoundsOnly = verify.Bounds.TryGetValue(ValueDomains.AutoDomainsBound, out var ad) && ad.Count > 0 && !ExprEvaluator.ToBool(ad[0]);
            CollectLiterals(spec.Actors.SelectMany(a => a.Handlers.SelectMany(h => h.Body)));
            foreach (var d in spec.Decisions)
            {
                foreach (var r in d.Rows) Lit(r.Condition);
                foreach (var term in d.Utility?.Terms ?? []) NumPool.AddRange([term.MinVal, term.MaxVal]);
            }
            foreach (var a in verify.Invariants.Concat(verify.Temporals)) Lit(a.Predicate);
            foreach (var e in spec.ExternFunctions) if (e.Ensures is not null) Lit(e.Ensures);
            foreach (var a in spec.Actors) foreach (var f in a.StateFields) Lit(f.DefaultValue);
        }

        private int Bound(string key, int fallback) =>
            Verify.Bounds.TryGetValue(key, out var v) && v.Count > 0 ? Convert.ToInt32(v[0], CultureInfo.InvariantCulture) : fallback;

        public IReadOnlyList<object>? UserBound(string name) =>
            Verify.Bounds.TryGetValue(name, out var v) && v.Count > 0 ? v : null;

        private void CollectLiterals(IEnumerable<ActorStmt> stmts)
        {
            foreach (var s in stmts)
            {
                switch (s)
                {
                    case RequireStmt r: Lit(r.Condition); break;
                    case StashUntilStmt su: Lit(su.Condition); break;
                    case AssignStmt a: Lit(a.Value); break;
                    case EmitStmt em: foreach (var x in em.Args) Lit(x); break;
                    case LetExternStmt le: foreach (var x in le.Args) Lit(x); break;
                    case LetDecideStmt ld: foreach (var x in ld.Args) Lit(x); break;
                    case IfStmt i:
                        Lit(i.Condition);
                        CollectLiterals(i.ThenBranch);
                        CollectLiterals(i.ElseBranch);
                        break;
                }
            }
        }

        private void Lit(Expr e)
        {
            switch (e)
            {
                case LiteralExpr { Value: string s }: StrPool.Add(s); break;
                case LiteralExpr { Value: { } v } when ExprEvaluator.IsNumeric(v): NumPool.Add(ExprEvaluator.ToDouble(v)); break;
                case TunableExpr t: NumPool.AddRange([t.MinVal, t.DefaultVal, t.MaxVal]); break;
                case UnaryExpr u: Lit(u.Operand); break;
                case BinaryExpr b: Lit(b.Left); Lit(b.Right); break;
                case CallExpr c: foreach (var a in c.Args) Lit(a); break;
                case SetLiteralExpr set: foreach (var a in set.Elements) Lit(a); break;
            }
        }
    }

    private sealed class Walk(Model m, Random rng)
    {
        private readonly Dictionary<(string Actor, string Key), ActorInstanceState> _instances = [];
        private readonly HashSet<string> _escalated = new(StringComparer.Ordinal);
        private readonly List<OrgEnvelope> _mailbox = [];
        private readonly Dictionary<(int, string), int> _firedPerKey = [];
        private readonly List<string> _trace = [];
        private int PendingCount => _mailbox.Count + _instances.Values.Sum(i => i.StashedEnvelopes.Count);
        private readonly List<(OrgStepKernel.TurnSession Session, NeedPreCommitEffect Need, string Label)> _parked = [];
        // The runtime fixes each tunable once per deployment; the checkers sweep {min, default, max}.
        private readonly Dictionary<string, double> _tunables = new(StringComparer.Ordinal);
        private double _cost;
        private int _envelopes;

        public RandomWalkViolation? Run(int maxSteps)
        {
            foreach (var a in m.Spec.Actors)
                foreach (var k in InitialKeys(a))
                    _instances[(a.Name, k)] = ActorInstanceState.CreateInitial(a);

            for (int step = 0; step < maxSteps; step++)
            {
                var deliverable = Enumerable.Range(0, _mailbox.Count).Where(i => m.Actors.ContainsKey(_mailbox[i].Target)).ToList();
                bool canInput = PendingCount < m.MaxMailbox && m.Verify.ExternalEmits.Count > 0;
                if (!canInput && deliverable.Count == 0 && _parked.Count == 0) return null;
                if (_parked.Count > 0 && (deliverable.Count == 0 && !canInput || rng.NextDouble() < 0.3))
                {
                    if (Resume() is { } rv) return rv;
                }
                else if (canInput && (deliverable.Count == 0 || rng.NextDouble() < 0.45))
                {
                    WorldInput();
                    continue;
                }
                else
                {
                    var i = deliverable[rng.Next(deliverable.Count)];
                    var env = _mailbox[i];
                    _mailbox.RemoveAt(i);
                    if (Deliver(env) is { } v) return v;
                }
                // Past the mailbox bound the checker would have stopped this path (or failed it), so stop the walk too.
                if (PendingCount > m.MaxMailbox) return null;
            }
            return null;
        }

        private IEnumerable<string> InitialKeys(ActorDecl a)
        {
            if (a.KeyBy is null) return [OrgStepKernel.SingletonKey];
            var vals = m.UserBound(ValueDomains.ActorKeysBound(a.Name)) ?? m.UserBound(a.KeyBy.Name) ?? m.UserBound("Id") ?? ["K1"];
            return vals.Select(v => v.ToString()!).Distinct(StringComparer.Ordinal);
        }

        private void WorldInput()
        {
            int ei = rng.Next(m.Verify.ExternalEmits.Count);
            var ext = m.Verify.ExternalEmits[ei];
            if (!m.Msgs.TryGetValue(ext.MsgType, out var msg)) return;
            var keyField = m.Actors.TryGetValue(ext.TargetActor, out var target) ? target.KeyBy?.Name : null;
            var payload = msg.Fields.ToDictionary(f => f.Name, f => PayloadValue(msg, f, f.Name == keyField, ext.TargetActor), StringComparer.Ordinal);
            var key = target is not null
                ? OrgStepKernel.ResolveEntityKey(target, payload)
                : System.Text.Json.JsonSerializer.Serialize(msg.Fields.Where(f => f.TypeName == "Id").Select(f => payload[f.Name]?.ToString() ?? ""));
            // The runtime boundary rejects a payload its declared types can't hold (e.g. an Int beyond int32): no input.
            try { payload = OrgValueTypes.CoercePayload(payload, msg); }
            catch (OrgValueTypeException ex)
            {
                _trace.Add($"ingress rejects {ext.MsgType}({FormatPayload(payload)}): {ex.Message}");
                return;
            }
            // Equal payloads are fresh inputs, not retries of the same envelope.
            var fired = _firedPerKey.GetValueOrDefault((ei, key));
            if (fired >= m.MaxWorldPerKey) return;
            _firedPerKey[(ei, key)] = fired + 1;
            _mailbox.Add(new OrgEnvelope($"e{++_envelopes}", "walk", ext.ExternalName, ext.TargetActor, ext.MsgType, payload));
            _trace.Add($"world {ext.ExternalName}: {ext.MsgType}({FormatPayload(payload)}) -> {ext.TargetActor}");
        }

        private ActorInstanceState Instance(ActorDecl actor, string key)
        {
            if (!_instances.TryGetValue((actor.Name, key), out var committed))
                _instances[(actor.Name, key)] = committed = ActorInstanceState.CreateInitial(actor);
            return committed;
        }

        private double ToolCost(string tool) => m.Spec.Tools.FirstOrDefault(t => t.Name == tool)?.CostUsd ?? 0.0;

        private object? PayloadValue(MsgDecl msg, FieldDecl f, bool isKey, string? targetActor = null)
        {
            // Like `Id` universes, the instances a world input can address are part of the verified scope: each new key
            // gets its own world-input budget. A non-`Id` key ranges over the checker's key universe, its field domain.
            if (isKey && f.TypeName != "Id")
            {
                var keys = ValueDomains.For(m.Spec, m.Verify).MessageFieldDomain(msg, f, targetActor);
                return keys[rng.Next(keys.Count)];
            }
            if (m.BoundsOnly && f.TypeName != "Id")
            {
                var listed = (m.UserBound(f.Name) ?? []).Concat(m.UserBound(f.TypeName) ?? []).ToList();
                if (listed.Count > 0) return listed[rng.Next(listed.Count)];
            }
            // Sometimes an integer beyond int32, which the runtime boundary must reject.
            if (f.TypeName == "Int" && rng.NextDouble() < 0.03) return rng.NextDouble() < 0.5 ? 3_000_000_000L : (long)int.MinValue - 1;
            return RandomValue(f.TypeName, f.Name);
        }

        private RandomWalkViolation? Deliver(OrgEnvelope env)
        {
            var actor = m.Actors[env.Target];
            // Like the runtime's dispatch: restore declared field types. World inputs were checked at ingress, so a
            // rejection here is an internal emit the declared types can't hold.
            try { env = OrgValueTypes.CoerceEnvelope(env, m.Msgs); }
            catch (OrgValueTypeException ex)
            {
                _trace.Add($"{env.Target} rejects {env.MsgType}({FormatPayload(env.Payload)}): {ex.Message}");
                return new RandomWalkViolation("ContractViolation:PAYLOAD_TYPE", _trace.ToList());
            }
            var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
            OrgStepKernel.TurnSession session;
            try { session = m.Kernel.BeginTurn(actor, key, Instance(actor, key), env); }
            catch (OrgAclDeniedException) { return null; }
            return Drive(session, session.Advance(), $"{actor.Name}[{key}] on {env.MsgType}({FormatPayload(env.Payload)})", env);
        }

        private RandomWalkViolation? Resume()
        {
            int pi = rng.Next(_parked.Count);
            var (session, need, label) = _parked[pi];
            _parked.RemoveAt(pi);
            // The runtime re-acquires the actor lock and rebases the turn onto the latest committed state.
            session.RebaseState(Instance(session.Actor, session.EntityKey));
            // A result we can't sample leaves the turn waiting forever, which is a valid runtime prefix.
            if (!TryEffectResult(session, need.Effect, out var value)) return null;
            return Drive(session, session.Resume(need.ContinuationId, value), $"resume {label} [{Format(value)}]", null);
        }

        /// <param name="env">The delivered message, re-queued if no effect result is found; null for a resumed turn.</param>
        private RandomWalkViolation? Drive(OrgStepKernel.TurnSession session, StepOutcome outcome, string label, OrgEnvelope? env)
        {
            var actor = session.Actor;
            var key = session.EntityKey;
            var effects = new List<string>();
            double spent = 0.0;
            while (outcome is NeedPreCommitEffect need)
            {
                double cost = need.Effect is InvokePreCommitToolEffect te ? ToolCost(te.ToolName) : 0.0;
                if ((actor.IsReentrant || session.Handler.IsReentrant) && need.Effect is not EvalDecisionEffect && _parked.Count < m.MaxSuspendedTurns && rng.NextDouble() < 0.35)
                {
                    // Charged now, like the checkers: the call is in flight while other turns interleave.
                    _cost += spent + cost;
                    _parked.Add((session, need, label));
                    _trace.Add($"{label}{(effects.Count > 0 ? $" effects=[{string.Join(", ", effects)}]" : "")} -> parked at {need.Effect.GetType().Name}");
                    return CheckInvariants();
                }
                if (!TryEffectResult(session, need.Effect, out var value))
                {
                    // No contract-respecting result found by sampling: leave the message pending.
                    if (env is not null) _mailbox.Add(env);
                    return null;
                }
                spent += cost;
                effects.Add(Format(value));
                outcome = session.Resume(need.ContinuationId, value);
            }

            label += effects.Count > 0 ? $" effects=[{string.Join(", ", effects)}]" : "";
            switch (outcome)
            {
                case Committed c:
                    _instances[(actor.Name, key)] = c.NewState;
                    _cost += spent;
                    foreach (var o in c.Outbox)
                    {
                        if (o is EmitMessageOutbox em && em.Target != "External")
                            _mailbox.Add(new OrgEnvelope($"e{++_envelopes}", "walk", actor.Name, em.Target, em.MsgType, em.Payload));
                        else if (o is EscalateOutbox) _escalated.Add(key);
                        else if (o is InvokeIrreversibleToolOutbox call) _cost += ToolCost(call.ToolName);
                    }
                    _mailbox.AddRange(c.UnstashedToReplay);
                    _trace.Add($"{label} -> committed");
                    return PendingCount > m.MaxMailbox ? null : CheckInvariants();
                case GuardBlocked:
                    // The outbox is discarded; pre-commit spend stays charged.
                    _cost += spent;
                    _trace.Add($"{label} -> guard-blocked");
                    return CheckInvariants();
                case Stashed s:
                    _instances[(actor.Name, key)] = s.UpdatedState;
                    _cost += spent;
                    _trace.Add($"{label} -> stashed");
                    return PendingCount > m.MaxMailbox ? null : CheckInvariants();
                case ContractViolation cv:
                    _trace.Add($"{label} -> contract violation {cv.Code}");
                    return new RandomWalkViolation($"ContractViolation:{cv.Code}", _trace.ToList());
                default:
                    _trace.Add($"{label} -> {outcome.GetType().Name}");
                    return null;
            }
        }

        private RandomWalkViolation? CheckInvariants()
        {
            foreach (var inv in m.Verify.Invariants)
            {
                if (inv.TargetCollection == "__global__")
                {
                    // Agents are never delivered, so no tokens or agent steps accrue.
                    var g = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["correlation_cost"] = Math.Round(_cost, 6),
                        ["correlation_tokens"] = 0,
                        ["agent_steps"] = 0
                    };
                    if (!Holds(inv.Predicate, g))
                        return new RandomWalkViolation(inv.Name, _trace.ToList());
                    continue;
                }
                foreach (var ((actor, key), state) in _instances)
                {
                    if (actor != inv.TargetCollection) continue;
                    var view = new Dictionary<string, object?>(state.Fields, StringComparer.Ordinal);
                    if (!view.ContainsKey("escalated")) view["escalated"] = _escalated.Contains(key);
                    var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [inv.QuantifierVar] = view };
                    if (!Holds(inv.Predicate, env))
                        return new RandomWalkViolation(inv.Name, _trace.ToList());
                }
            }
            return null;
        }

        // Like the checker and the kernel's live check: an invariant that cannot be evaluated does not hold.
        private static bool Holds(Expr predicate, IReadOnlyDictionary<string, object?> env)
        {
            try { return ExprEvaluator.ToBool(ExprEvaluator.Evaluate(predicate, env)); }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { return false; }
        }

        private bool TryEffectResult(OrgStepKernel.TurnSession session, PreCommitEffect effect, out object? value)
        {
            value = null;
            switch (effect)
            {
                case EvalJudgeEffect je:
                {
                    var judge = m.Spec.Judges.First(j => j.Name == je.JudgeName);
                    var cell = new Dictionary<string, object?>(StringComparer.Ordinal) { ["status"] = rng.NextDouble() < 0.85 ? "Ok" : "Uncertain" };
                    foreach (var q in judge.Questions)
                    {
                        cell[q.Name] = q switch
                        {
                            NoulQuestion => Probability(),
                            ChoiceQuestion cq => new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["value"] = cq.Options.Keys.ElementAt(rng.Next(cq.Options.Count)),
                                ["confidence"] = Probability()
                            },
                            ScoreQuestion sq => new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["score"] = (double)rng.Next(Math.Max(1, sq.Levels.Count)),
                                ["confidence"] = Probability()
                            },
                            _ => null
                        };
                    }
                    value = cell;
                    return true;
                }
                case InvokePreCommitToolEffect te:
                {
                    var type = m.Spec.Tools.FirstOrDefault(t => t.Name == te.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == te.OpName)?.ReturnType ?? "Str";
                    if (!session.PendingResultIsBound)
                    {
                        if (type == "Int") value = 0;
                        return true;
                    }
                    if (m.UserBound(te.OpName) is { } pinned) value = pinned[rng.Next(pinned.Count)];
                    else value = type == "Str" && rng.NextDouble() < 0.6 ? (rng.NextDouble() < 0.5 ? "Passed" : "Failed") : RandomValue(type, te.OpName);
                    return true;
                }
                case InvokeExternFnEffect ee:
                {
                    var decl = ee.ExternDecl;
                    var candidates = new List<object?>();
                    if (m.UserBound(decl.Name) is { } pinned) candidates.AddRange(pinned);
                    else
                    {
                        for (int i = 0; i < 24; i++) candidates.Add(RandomValue(decl.ReturnType, decl.Name));
                        if (decl.ReturnType is "Int" or "Int64" or "Float" or "Double" or "Decimal")
                            foreach (var arg in ee.NamedArgs.Values.Where(a => a is not null && ExprEvaluator.IsNumeric(a)))
                                for (int d = -3; d <= 3; d++)
                                    candidates.Add(decl.ReturnType is "Int" or "Int64"
                                        ? OrgValueTypes.Coerce(Math.Round(ExprEvaluator.ToDouble(arg)) + d, decl.ReturnType)
                                        : ExprEvaluator.ToDouble(arg) + d * 0.01);
                    }
                    var ok = candidates.Where(v =>
                    {
                        if (decl.Ensures is null) return true;
                        var env = new Dictionary<string, object?>(ee.NamedArgs, StringComparer.Ordinal) { ["result"] = v };
                        return ExprEvaluator.ToBool(ExprEvaluator.Evaluate(decl.Ensures, env));
                    }).ToList();
                    if (ok.Count == 0) return false;
                    value = ok[rng.Next(ok.Count)];
                    return true;
                }
                case EvalDecisionEffect de:
                {
                    var tunables = (de.Decision.Utility is not null
                            ? de.Decision.Utility.HardConstraints.Concat(de.Decision.Utility.Terms.Select(t => t.ValueExpr))
                            : de.Decision.Rows.SelectMany(r => new[] { r.Condition, r.Result }))
                        .SelectMany(ExprEvaluator.TunablesInEvaluationOrder).ToList();
                    var overrides = new Dictionary<string, double>(StringComparer.Ordinal);
                    for (int i = 0; i < tunables.Count; i++)
                    {
                        var k = $"{de.Decision.Name}#{i}";
                        if (!_tunables.TryGetValue(k, out var tv))
                        {
                            var t = tunables[i];
                            var dom = ValueDomains.For(m.Spec, m.Verify).TunableDomain(de.Decision.Name, i, t);
                            tv = rng.NextDouble() < 0.7
                                ? dom[rng.Next(dom.Count)]
                                : t.MinVal + rng.NextDouble() * (t.MaxVal - t.MinVal);
                            _tunables[k] = tv;
                        }
                        overrides[k] = tv;
                    }
                    value = ExprEvaluator.EvaluateDecision(de.Decision, de.Args, tunableOverrides: overrides, allDecisions: m.Decisions);
                    return true;
                }
                default:
                    return false;
            }
        }

        private double Probability()
        {
            var pool = m.NumPool.Where(x => x is >= 0 and <= 1).ToList();
            if (pool.Count > 0 && rng.NextDouble() < 0.5)
                return Math.Clamp(Math.Round(pool[rng.Next(pool.Count)] + (rng.Next(3) - 1) * 0.001, 4), 0, 1);
            return Math.Round(rng.NextDouble(), 3);
        }

        private object? RandomValue(string type, string name)
        {
            double r = rng.NextDouble();
            switch (type)
            {
                case "Id":
                {
                    var ids = m.UserBound(name) ?? m.UserBound("Id") ?? ["K1"];
                    return ids[rng.Next(ids.Count)].ToString();
                }
                case "Int":
                case "Int64":
                {
                    if (r < 0.3) return rng.Next(-3, 4);
                    if (r < 0.7 && m.NumPool.Count > 0)
                    {
                        var near = Math.Round(m.NumPool[rng.Next(m.NumPool.Count)]) + rng.Next(-2, 3);
                        if (type == "Int64" && near >= long.MinValue && near < (double)long.MaxValue) return (long)near;
                        return (int)Math.Clamp(near, int.MinValue, int.MaxValue);
                    }
                    if (r < 0.85) return rng.Next(-30, 31);
                    return rng.Next(-500, 501);
                }
                case "Float":
                case "Double":
                case "Decimal":
                {
                    if (r < 0.5 && m.NumPool.Count > 0)
                        return Math.Round(m.NumPool[rng.Next(m.NumPool.Count)] + (rng.Next(5) - 2) * 0.005, 4);
                    return Math.Round(rng.NextDouble() * 3 - 1, 3);
                }
                case "Str":
                {
                    if (r < 0.35 && m.StrPool.Count > 0) return m.StrPool[rng.Next(m.StrPool.Count)];
                    if (r < 0.55) return new string(Enumerable.Range(0, rng.Next(0, 6)).Select(_ => (char)('a' + rng.Next(3))).ToArray());
                    if (r < 0.8 && m.NumPool.Count > 0)
                    {
                        var len = (int)Math.Round(m.NumPool[rng.Next(m.NumPool.Count)]) + rng.Next(-1, 2);
                        if (len is >= 0 and <= 5000) return new string('x', len);
                    }
                    return new string('x', rng.Next(0, 400));
                }
                case "Bool":
                    return rng.NextDouble() < 0.5;
                case "Hash":
                    return $"H{rng.Next(1, 4)}";
                case var t when t.StartsWith("Set<", StringComparison.Ordinal):
                {
                    var set = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = rng.Next(0, 4); i > 0; i--)
                        set.Add(m.StrPool.Count > 0 && rng.NextDouble() < 0.6 ? m.StrPool[rng.Next(m.StrPool.Count)] : $"s{rng.Next(3)}");
                    return set;
                }
                default:
                {
                    var en = m.Spec.Enums.FirstOrDefault(e => e.Name == type);
                    return en is { Values.Count: > 0 } ? en.Values[rng.Next(en.Values.Count)] : "v";
                }
            }
        }

        private static string FormatPayload(IReadOnlyDictionary<string, object?> p) =>
            string.Join(", ", p.Select(kv => $"{kv.Key}={Format(kv.Value)}"));

        private static string Format(object? v) => v switch
        {
            string { Length: > 16 } s => $"\"{s[..6]}...\"(len={s.Length})",
            string s => $"\"{s}\"",
            IEnumerable<string> set => "{" + string.Join(",", set.OrderBy(x => x, StringComparer.Ordinal)) + "}",
            IReadOnlyDictionary<string, object?> d => "{" + string.Join(", ", d.Select(kv => $"{kv.Key}={Format(kv.Value)}")) + "}",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v?.ToString() ?? "null"
        };
    }
}
