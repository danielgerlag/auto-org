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
/// spec's own literals and their neighbours, strings of many lengths). It only takes steps the verified scope allows
/// (world inputs per key, mailbox size, `Id` universes, extern/tool bounds and `ensures`), so if the BFS checker passed
/// a spec, no walk may break one of its invariants. Agents, approvals and ticks are never delivered: leaving them pending
/// is a valid prefix of a runtime execution, so the walks stay sound without modelling them.
/// </summary>
public static class RandomRuntimeWalker
{
    public static RandomWalkViolation? FindViolation(OrgSpec spec, VerifyDecl verify, int seed, int walks = 40, int maxSteps = 30)
    {
        // Bounds-only mode only claims the listed values, which random values would step outside of.
        if (verify.Bounds.TryGetValue(ValueDomains.AutoDomainsBound, out var ad) && ad.Count > 0 && !ExprEvaluator.ToBool(ad[0]))
            return null;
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
        public int MaxMailbox { get; }
        public int MaxWorldPerKey { get; }
        public List<double> NumPool { get; } = [];
        public List<string> StrPool { get; } = [];

        public Model(OrgSpec spec, VerifyDecl verify)
        {
            Spec = spec;
            Verify = verify;
            Kernel = new OrgStepKernel(spec, enforceLocalInvariants: false);
            Actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
            Msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
            MaxMailbox = Bound("MaxMailboxes", VerificationDefaults.MaxMailboxes);
            MaxWorldPerKey = Bound(OrgModelChecker.MaxWorldInputsPerKeyBound, 2);
            CollectLiterals(spec.Actors.SelectMany(a => a.Handlers.SelectMany(h => h.Body)));
            foreach (var d in spec.Decisions) foreach (var r in d.Rows) Lit(r.Condition);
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
        private readonly HashSet<string> _firedPayloads = new(StringComparer.Ordinal);
        private readonly List<string> _trace = [];
        private int _envelopes;

        public RandomWalkViolation? Run(int maxSteps)
        {
            foreach (var a in m.Spec.Actors)
                foreach (var k in InitialKeys(a))
                    _instances[(a.Name, k)] = ActorInstanceState.CreateInitial(a);

            for (int step = 0; step < maxSteps; step++)
            {
                var deliverable = Enumerable.Range(0, _mailbox.Count).Where(i => m.Actors.ContainsKey(_mailbox[i].Target)).ToList();
                bool canInput = _mailbox.Count < m.MaxMailbox && m.Verify.ExternalEmits.Count > 0;
                if (!canInput && deliverable.Count == 0) return null;
                if (canInput && (deliverable.Count == 0 || rng.NextDouble() < 0.45))
                {
                    WorldInput();
                    continue;
                }
                var i = deliverable[rng.Next(deliverable.Count)];
                var env = _mailbox[i];
                _mailbox.RemoveAt(i);
                if (Deliver(env) is { } v) return v;
                // Past the mailbox bound the checker would have stopped this path (or failed it), so stop the walk too.
                if (_mailbox.Count > m.MaxMailbox) return null;
            }
            return null;
        }

        private IEnumerable<string> InitialKeys(ActorDecl a)
        {
            if (a.KeyBy is null) return [OrgStepKernel.SingletonKey];
            var vals = m.UserBound(a.KeyBy.Name) ?? m.UserBound("Id") ?? ["K1"];
            return vals.Select(v => v.ToString()!).Distinct(StringComparer.Ordinal);
        }

        private void WorldInput()
        {
            int ei = rng.Next(m.Verify.ExternalEmits.Count);
            var ext = m.Verify.ExternalEmits[ei];
            if (!m.Msgs.TryGetValue(ext.MsgType, out var msg)) return;
            var payload = msg.Fields.ToDictionary(f => f.Name, f => RandomValue(f.TypeName, f.Name), StringComparer.Ordinal);
            var key = m.Actors.TryGetValue(ext.TargetActor, out var actor)
                ? OrgStepKernel.ResolveEntityKey(actor, payload)
                : string.Join(",", msg.Fields.Where(f => f.TypeName == "Id").Select(f => payload[f.Name]?.ToString() ?? ""));
            var fp = $"{ei}|{string.Join(";", payload.Select(kv => $"{kv.Key}={Format(kv.Value)}"))}";
            if (_firedPerKey.GetValueOrDefault((ei, key)) >= m.MaxWorldPerKey || !_firedPayloads.Add(fp)) return;
            _firedPerKey[(ei, key)] = _firedPerKey.GetValueOrDefault((ei, key)) + 1;
            _mailbox.Add(new OrgEnvelope($"e{++_envelopes}", "walk", ext.ExternalName, ext.TargetActor, ext.MsgType, payload));
            _trace.Add($"world {ext.ExternalName}: {ext.MsgType}({FormatPayload(payload)}) -> {ext.TargetActor}");
        }

        private RandomWalkViolation? Deliver(OrgEnvelope env)
        {
            var actor = m.Actors[env.Target];
            var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
            if (!_instances.TryGetValue((actor.Name, key), out var committed))
                _instances[(actor.Name, key)] = committed = ActorInstanceState.CreateInitial(actor);

            OrgStepKernel.TurnSession session;
            try { session = m.Kernel.BeginTurn(actor, key, committed, env); }
            catch (OrgAclDeniedException) { return null; }

            var effects = new List<string>();
            var outcome = session.Advance();
            while (outcome is NeedPreCommitEffect need)
            {
                if (!TryEffectResult(session, need.Effect, out var value))
                {
                    // No contract-respecting result found by sampling: leave the message pending.
                    _mailbox.Add(env);
                    return null;
                }
                effects.Add(Format(value));
                outcome = session.Resume(need.ContinuationId, value);
            }

            var label = $"{actor.Name}[{key}] on {env.MsgType}({FormatPayload(env.Payload)}){(effects.Count > 0 ? $" effects=[{string.Join(", ", effects)}]" : "")}";
            switch (outcome)
            {
                case Committed c:
                    _instances[(actor.Name, key)] = c.NewState;
                    foreach (var o in c.Outbox)
                    {
                        if (o is EmitMessageOutbox em && em.Target != "External")
                            _mailbox.Add(new OrgEnvelope($"e{++_envelopes}", "walk", actor.Name, em.Target, em.MsgType, em.Payload));
                        else if (o is EscalateOutbox) _escalated.Add(key);
                    }
                    _mailbox.AddRange(c.UnstashedToReplay);
                    _trace.Add($"{label} -> committed");
                    return _mailbox.Count > m.MaxMailbox ? null : CheckInvariants();
                case Stashed s:
                    _instances[(actor.Name, key)] = s.UpdatedState;
                    _trace.Add($"{label} -> stashed");
                    return null;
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
                if (inv.TargetCollection == "__global__") continue;
                foreach (var ((actor, key), state) in _instances)
                {
                    if (actor != inv.TargetCollection) continue;
                    var view = new Dictionary<string, object?>(state.Fields, StringComparer.Ordinal);
                    if (!view.ContainsKey("escalated")) view["escalated"] = _escalated.Contains(key);
                    var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [inv.QuantifierVar] = view };
                    if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(inv.Predicate, env)))
                        return new RandomWalkViolation(inv.Name, _trace.ToList());
                }
            }
            return null;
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
                            ScoreQuestion sq => (double)rng.Next(Math.Max(1, sq.Levels.Count)),
                            _ => null
                        };
                    }
                    value = cell;
                    return true;
                }
                case InvokePreCommitToolEffect te:
                {
                    if (!session.PendingResultIsBound) return true;
                    var type = m.Spec.Tools.FirstOrDefault(t => t.Name == te.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == te.OpName)?.ReturnType ?? "Str";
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
                        if (decl.ReturnType is "Int" or "Float")
                            foreach (var arg in ee.NamedArgs.Values.Where(a => a is not null && ExprEvaluator.IsNumeric(a)))
                                for (int d = -3; d <= 3; d++)
                                    candidates.Add(decl.ReturnType == "Int" ? (int)(ExprEvaluator.ToDouble(arg) + d) : ExprEvaluator.ToDouble(arg) + d * 0.01);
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
                {
                    if (r < 0.3) return rng.Next(-3, 4);
                    if (r < 0.7 && m.NumPool.Count > 0) return (int)Math.Round(m.NumPool[rng.Next(m.NumPool.Count)]) + rng.Next(-2, 3);
                    if (r < 0.85) return rng.Next(-30, 31);
                    return rng.Next(-500, 501);
                }
                case "Float":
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
