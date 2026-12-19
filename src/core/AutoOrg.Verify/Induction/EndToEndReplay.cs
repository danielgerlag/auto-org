using System.Globalization;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

public static partial class InductiveInvariantProver
{
    private sealed partial class ProverContext
    {
        private sealed record PlannedInput(ActorStmt Statement, bool Active, object? Value);

        /// <summary>One concrete turn read from a solver model: its input and the pre-commit results it receives.</summary>
        private sealed record PlannedTurn(ActorDecl Actor, ActorHandler Handler, string Instance, string Sender, bool Open,
            Dictionary<string, object?> Payload, List<PlannedInput> Inputs);

        private sealed record ReplayPlan(List<PlannedTurn> Turns, Dictionary<string, double> Overrides);

        /// <summary>
        /// Whether <paramref name="src"/> can deliver this handler's input without another actor producing it: an external
        /// sender (any name that is not an internal principal), an agent declaring the route, or a timer, reminder or
        /// role-task response (whose scheduling or assignment the whole-org replay checks).
        /// </summary>
        private bool IsOpenSource(ActorDecl actor, ActorHandler h, string src)
        {
            if (h.HandlerKind is "timer" or "reminder") return true;
            // Role-task responses arrive only through the signed role-task endpoint, from a role answering an assignment.
            if (IsRoleTaskMessage(h)) return IsRoleSender(src);
            if (spec.Agents.FirstOrDefault(a => a.Name == src) is { } agent)
                return spec.Actors.All(a => a.Name != src) && !_roles.Contains(src) &&
                       agent.Emits.Any(r => r.MsgType == h.MsgType && r.Targets.Contains(actor.Name));
            return src != "*" && ExternalIngressGuard.Validate(spec, src, h.MsgType, out _) &&
                   ExternalIngressGuard.ValidateRoute(spec, actor.Name, src, h.MsgType, out _);
        }

        private bool IsRoleTaskMessage(ActorHandler h) => spec.RoleTaskDecls.Any(rt => rt.Name == h.MsgType);

        private bool IsRoleSender(string src) =>
            _roles.Contains(src) && spec.Actors.All(a => a.Name != src) && spec.Agents.All(a => a.Name != src);

        /// <summary>Reads the current solver model as concrete turns of <paramref name="actor"/>; null if it cannot be concretized.</summary>
        private ReplayPlan? ExtractPlan(ActorDecl actor, List<HandlerEnc> steps, SymbolicEncoder enc, SVal key, bool requireOpen = false)
        {
            var script = enc.Script;
            var literals = script.Literals.ToList();
            var literalValues = Session.GetValues(literals.Select(l => l.Value).ToList());
            var strings = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < literals.Count; i++) strings[literalValues[i].ToString()] = literals[i].Key;
            var used = strings.Values.ToHashSet(StringComparer.Ordinal);

            object Concrete(SVal v)
            {
                if (v.Sort == SSort.Record)
                    return v.Fields!.ToDictionary(f => f.Key, f => (object?)Concrete(f.Value), StringComparer.Ordinal);
                if (v.Sort is SSort.Unsupported or SSort.Set)
                    throw new EncodingUnsupportedException($"cannot concretize {v.Sort} witness input");
                var model = Session.GetValues([v.Term])[0];
                if (v.Sort == SSort.Str)
                {
                    var id = model.ToString();
                    if (strings.TryGetValue(id, out var literal)) return literal;
                    var text = $"value{strings.Count}";
                    while (used.Contains(text)) text += "_";
                    if (script.UsesStringLength &&
                        int.TryParse(Session.GetValues([$"({Smt.Length} {v.Term})"])[0].Render(), CultureInfo.InvariantCulture, out int length)
                        && length is > 0 and <= ValueDomains.MaxDerivedStringLength)
                        text = ValueDomains.FreshStrings(length, used).FirstOrDefault() ?? text;
                    strings.Add(id, text);
                    used.Add(text);
                    return text;
                }
                if (v.Sort == SSort.Bool && model.TryGetBool(out var b)) return b;
                if (v.Sort == SSort.Int && int.TryParse(model.Render(), CultureInfo.InvariantCulture, out var n)) return n;
                if (v.Sort == SSort.Real && double.TryParse(model.Render(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    && double.IsFinite(d)) return d;
                throw new EncodingUnsupportedException($"cannot concretize {v.Sort} witness value {model.Render()}");
            }

            // Every turn in the trace uses the same decision configuration, including
            // after a numeric-string refinement has selected a different solver model.
            var overrides = enc.DecisionTunables.ToDictionary(kv => kv.Key, kv => (double)Concrete(kv.Value), StringComparer.Ordinal);
            string? instance = actor.KeyBy is null ? OrgStepKernel.SingletonKey : null;
            var turns = new List<PlannedTurn>();
            foreach (var step in steps)
            {
                var h = step.Handler;
                var payload = step.Payload.Fields!.Where(f => f.Value.Sort != SSort.Unsupported)
                    .ToDictionary(f => f.Key, f => (object?)Concrete(f.Value), StringComparer.Ordinal);
                if (HandlerMessageDecl(actor, h) is { } decl)
                {
                    if (decl.Fields.Count != payload.Count && !IsRoleTaskResponse(h, requireAllRoles: true))
                    {
                        foreach (var field in decl.Fields.Where(f => !payload.ContainsKey(f.Name)))
                            payload[field.Name] = field.TypeName switch
                            {
                                "Int64" => 0L,
                                var t when t.EndsWith('?') => null,
                                var t when t.StartsWith("List<", StringComparison.Ordinal) || t.StartsWith("Set<", StringComparison.Ordinal)
                                    => Array.Empty<object>(),
                                _ => throw new EncodingUnsupportedException($"cannot materialize {decl.Name}.{field.Name}")
                            };
                    }
                    payload = OrgValueTypes.CoercePayload(payload, decl);
                    var routed = OrgStepKernel.ResolveEntityKey(actor, payload);
                    instance ??= routed;
                    if (routed != instance) return null;
                }
                instance ??= (string)Concrete(key);
                string? sender;
                if (IsRoleTaskResponse(h, requireAllRoles: true))
                    sender = payload.GetValueOrDefault("role") as string;
                else
                {
                    var allowed = h.AllowedSources.Where(src => SatisfiesSenderContract(h, src, payload)).ToList();
                    sender = allowed.FirstOrDefault(src => IsOpenSource(actor, h, src)) ?? allowed.FirstOrDefault();
                }
                if (sender is null || !h.AllowedSources.Contains(sender)) return null;
                bool open = IsOpenSource(actor, h, sender);
                if (requireOpen && !open) return null;
                var inputs = new List<PlannedInput>();
                foreach (var input in step.Run.ReplayInputs)
                {
                    if (!Session.GetValues([input.Path])[0].TryGetBool(out bool active)) return null;
                    inputs.Add(new(input.Statement, active, active && input.Result is not null ? Concrete(input.Result) : null));
                }
                turns.Add(new(actor, h, instance, sender, open, payload, inputs));
            }
            return new(turns, overrides);
        }

        /// <summary>Executes one planned turn on <paramref name="kernel"/>; null when the runtime does not commit it as planned.</summary>
        private static (Committed Commit, List<ModelBinding> Effects)? Execute(OrgStepKernel kernel, PlannedTurn t, ActorInstanceState state, string envelopeId)
        {
            var env = new OrgEnvelope(envelopeId, t.Instance, t.Sender, t.Actor.Name, t.Handler.MsgType, t.Payload);
            try
            {
                if (!ReferenceEquals(kernel.AuthorizeInboundRoute(t.Actor, env), t.Handler)) return null;
            }
            catch (OrgAclDeniedException) { return null; }
            var turn = kernel.BeginTurn(t.Actor, t.Instance, state, env);
            var outcome = turn.Advance();
            var effects = new List<ModelBinding>();
            foreach (var input in t.Inputs)
            {
                if (!input.Active) continue;
                if (outcome is not NeedPreCommitEffect need) return null;
                string? name = (input.Statement, need.Effect) switch
                {
                    (LetJudgeStmt j, EvalJudgeEffect e) when j.JudgeName == e.JudgeName => $"judge {j.JudgeName}",
                    (LetExternStmt f, InvokeExternFnEffect e) when f.ExternName == e.ExternDecl.Name => $"extern {f.ExternName}",
                    (LetCallStmt c, InvokePreCommitToolEffect e) when c.ToolName == e.ToolName && c.OpName == e.OpName => $"call {c.ToolName}.{c.OpName}",
                    _ => null
                };
                if (name is null) return null;
                effects.Add(new(name, FormatConcrete(input.Value)));
                try { outcome = turn.Resume(need.ContinuationId, input.Value); }
                catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { return null; }
            }
            return outcome is Committed commit ? (commit, effects) : null;
        }

        private static CounterexampleStep Step(PlannedTurn t, ActorInstanceState state, List<ModelBinding> effects, bool qualify)
        {
            var message = new List<ModelBinding> { new(t.Actor.KeyBy?.Name ?? "key", FormatConcrete(t.Instance)) };
            message.AddRange(t.Payload.Select(f => new ModelBinding($"{t.Handler.ParamName}.{f.Key}", FormatConcrete(f.Value))));
            var label = qualify ? $"{t.Actor.Name} {Describe(t.Handler)}" : Describe(t.Handler);
            return new(label, message, effects, state.Fields.Select(f => new ModelBinding(f.Key, FormatConcrete(f.Value))).ToList());
        }

        /// <summary>
        /// Replays <paramref name="plan"/> on the actor's own turns: the shortest prefix that breaks
        /// <paramref name="target"/>, or null when the runtime does not reproduce it.
        /// </summary>
        private List<CounterexampleStep>? RunLocal(ActorDecl actor, Pred target, ReplayPlan plan)
            => RunLocal(actor, c => !HoldsInState(target, c.NewState), plan);

        /// <summary>Replays <paramref name="plan"/> on the actor's own turns until a commit satisfies <paramref name="reached"/>.</summary>
        private List<CounterexampleStep>? RunLocal(ActorDecl actor, Func<Committed, bool> reached, ReplayPlan plan)
        {
            var kernel = new OrgStepKernel(spec, plan.Overrides, enforceLocalInvariants: false);
            var state = ActorInstanceState.CreateInitial(actor);
            var trace = new List<CounterexampleStep>();
            foreach (var t in plan.Turns)
            {
                foreach (var assumption in ApplicableAssumptions(actor, t.Handler))
                {
                    var contract = assumption.Contract;
                    var args = new Dictionary<string, object?> { [contract.QuantifierVar] = t.Payload };
                    try { if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(contract.Predicate, args))) return null; }
                    catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { return null; }
                }
                if (Execute(kernel, t, state, $"bmc-{trace.Count}") is not var (commit, effects)) return null;
                state = commit.NewState;
                trace.Add(Step(t, state, effects, qualify: false));
                if (reached(commit))
                {
                    plan.Turns.RemoveRange(trace.Count, plan.Turns.Count - trace.Count);
                    return trace;
                }
            }
            return null;
        }

        private sealed record EndToEndResult(List<CounterexampleStep>? Trace, string Detail);

        /// <summary>
        /// Tries to reproduce a locally replayed violation on the whole-org kernel: every input of the trace must come
        /// from the world (external senders, agents on declared routes), from a timer or reminder the trace scheduled,
        /// from a role task it assigned, or from an actor that a concrete producer trace from world inputs makes emit
        /// exactly that payload. Only a reproduced execution is a real bug.
        /// </summary>
        private EndToEndResult EndToEnd(ActorDecl actor, Pred target, ReplayPlan local)
            => EndToEnd(actor, c => !HoldsInState(target, c.NewState), local, "the violation");

        private EndToEndResult EndToEnd(ActorDecl actor, Func<Committed, bool> reached, ReplayPlan local, string what)
        {
            var schedule = new List<(PlannedTurn Turn, bool Consumer)>();
            var overrides = new Dictionary<string, double>(local.Overrides, StringComparer.Ordinal);
            var missing = new List<string>();
            foreach (var t in local.Turns)
            {
                if (!t.Open && Produce(t, overrides, schedule, MaxProducerLevels) is { } why) missing.Add(why);
                schedule.Add((t, true));
            }
            if (missing.Count == 0 && RunOrg(reached, schedule, overrides) is { } trace)
            {
                int producers = schedule.Count(s => !s.Consumer);
                return new(trace, $"Real bug: reproduced end-to-end on the whole-org kernel in {trace.Count} turn(s) from world inputs" +
                    (producers > 0 ? $", including {producers} producer turn(s)" : "") + " (payload values unbounded).");
            }
            var reason = missing.Count > 0
                ? string.Join(" ", missing.Distinct(StringComparer.Ordinal))
                : "The trace's inputs could not be scheduled on the whole-org kernel (unscheduled timer, unassigned role task or a payload no producer emitted).";
            return new(null, $"Locally reachable: {actor.Name}'s own turns reach {what} in {local.Turns.Count} step(s), " +
                $"but the trace is not reproduced end-to-end. {reason} Treat it as a counterexample to induction until a sender trace exists.");
        }

        /// <summary>
        /// Classifies a guarantee counterexample (found from an arbitrary invariant-satisfying pre-state) by searching
        /// from the actor's initial state for a turn that emits <paramref name="g"/>'s message violating its predicate,
        /// then replaying it end-to-end. Null when no bounded trace exists, so the result stays a CTI.
        /// </summary>
        private (EndToEndResult Result, List<CounterexampleStep> Local)? ClassifyGuaranteeFailure(ActorDecl actor, DomainContract g)
        {
            bool Violates(Committed c) => c.Outbox.OfType<EmitMessageOutbox>().Any(e => e.MsgType == g.MsgType && !MessageHolds(g, e.Payload));
            try
            {
                EndToEndResult? result = null;
                List<CounterexampleStep>? local = null;
                SymbolicSearch(actor, _ => true,
                    (enc, _, steps) => steps.Select(runs => Smt.Or(runs.Select(r => Smt.And(r.Guard, Smt.Or(r.Run.Emits
                        .Where(e => e.MsgType == g.MsgType && e.IllTyped is null)
                        .Select(e => Smt.And(e.PathCondition, Smt.Not(enc.EncodeMessagePredicate(g.Predicate, g.QuantifierVar, SVal.Record(e.Payload)))))))))).ToList(),
                    (enc, key, selected) =>
                    {
                        if (ExtractPlan(actor, selected, enc, key) is not { } p || RunLocal(actor, Violates, p) is not { } t) return false;
                        var classified = EndToEnd(actor, Violates, p, $"an emit of {g.MsgType} that breaks the guarantee");
                        if (local is null || classified.Trace is not null) (local, result) = (t, classified);
                        return classified.Trace is not null;
                    },
                    out _);
                return local is null || result is null ? null : (result, local);
            }
            catch (Exception ex) when (ex is EncodingUnsupportedException or SmtSolverException)
            {
                RestartSession();
                return null;
            }
        }

        private static bool MessageHolds(DomainContract g, IReadOnlyDictionary<string, object?> payload)
        {
            var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [g.QuantifierVar] = payload };
            try { return ExprEvaluator.ToBool(ExprEvaluator.Evaluate(g.Predicate, env)); }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { return false; }
        }

        private const int MaxProducerLevels = 3;

        /// <summary>
        /// Prepends to <paramref name="schedule"/> a producer trace that makes <paramref name="t"/>'s sender emit its input,
        /// recursively producing the producer's own actor-sent inputs. Returns why it failed, or null.
        /// </summary>
        private string? Produce(PlannedTurn t, Dictionary<string, double> overrides, List<(PlannedTurn Turn, bool Consumer)> schedule, int levels)
        {
            if (spec.Actors.FirstOrDefault(a => a.Name == t.Sender) is not { } producer || !IsPureActor(t.Sender))
                return $"{t.Sender} cannot deliver {t.Handler.MsgType} to {t.Actor.Name} from outside the org, and is not an actor whose emits the prover can search.";
            var plan = levels > 0 ? ProducerPlan(producer, t.Handler.MsgType, t.Actor.Name, t.Payload, requireOpen: levels == 1) : null;
            if (plan is null || plan.Overrides.Any(o => overrides.TryGetValue(o.Key, out var v) && v != o.Value))
                return DescribeMissing(t);
            foreach (var (k, v) in plan.Overrides) overrides[k] = v;
            foreach (var p in plan.Turns)
            {
                if (!p.Open && Produce(p, overrides, schedule, levels - 1) is not null) return DescribeMissing(t);
                schedule.Add((p, false));
            }
            return null;
        }

        private string DescribeMissing(PlannedTurn t)
        {
            var message = $"No trace from world inputs makes {t.Sender} emit {t.Handler.MsgType}{FormatConcrete(t.Payload)} " +
                          $"within {Math.Max(1, options.BmcDepth)} step(s) per producer.";
            if (SuggestSenderContract(t.Actor, t) is { } suggestion)
                message += $" If {t.Sender} must never send it, guard its `emit {t.Handler.MsgType}` so every payload satisfies " +
                           $"`{suggestion}`, or declare an invariant of {t.Sender} that implies it; the inferred sender contract then rules this trace out.";
            return message;
        }

        /// <summary>
        /// The weakest bound over the consumer's own constants that the witness payload violates, per numeric field: a
        /// sender contract that would exclude this trace.
        /// </summary>
        private string? SuggestSenderContract(ActorDecl consumer, PlannedTurn t)
        {
            if (!_messages.TryGetValue(t.Handler.MsgType, out var msg)) return null;
            var numbers = new SortedSet<double>();
            foreach (var e in ActorExprs(consumer)) CollectNumbers(e, numbers);
            foreach (var p in _inductiveSets.GetValueOrDefault(consumer.Name) ?? []) CollectNumbers(p.Expr, numbers);
            foreach (var v in spec.Verifications)
                foreach (var i in v.Invariants.Where(i => i.TargetCollection == consumer.Name))
                    CollectNumbers(i.Predicate, numbers);
            var parts = new List<string>();
            foreach (var f in msg.Fields.Where(f => SymbolicEncoder.SortOfType(f.TypeName) is SSort.Int or SSort.Real))
            {
                if (t.Payload.GetValueOrDefault(f.Name) is not { } raw || !ExprEvaluator.IsNumeric(raw)) continue;
                var value = ExprEvaluator.ToDouble(raw);
                string Lit(double d) => d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : AorgExprPrinter.FormatDouble(d);
                if (numbers.Where(c => c < value).Select(c => (double?)c).Max() is { } upper)
                    parts.Add($"{f.Name} <= {Lit(upper)}");
                else if (numbers.Where(c => c > value).Select(c => (double?)c).Min() is { } lower)
                    parts.Add($"{f.Name} >= {Lit(lower)}");
            }
            return parts.Count == 0 ? null : string.Join(" && ", parts);
        }

        /// <summary>
        /// A concrete trace of <paramref name="producer"/> whose last turn emits <paramref name="msgType"/> to
        /// <paramref name="consumer"/> with exactly <paramref name="payload"/> (driven only by open inputs when
        /// <paramref name="requireOpen"/>; otherwise its actor-sent inputs still need producers of their own).
        /// </summary>
        private ReplayPlan? ProducerPlan(ActorDecl producer, string msgType, string consumer, IReadOnlyDictionary<string, object?> payload, bool requireOpen)
        {
            try
            {
                ReplayPlan? plan = null;
                SymbolicSearch(producer, h => !requireOpen || h.HandlerKind is "timer" or "reminder" || h.AllowedSources.Any(s => IsOpenSource(producer, h, s)),
                    (enc, _, steps) => steps.Select(runs => Smt.Or(runs.Select(r => Smt.And(r.Guard, Smt.Or(r.Run.Emits
                        .Where(e => e.MsgType == msgType && e.IllTyped is null && e.Targets.Contains(consumer))
                        .Select(e => Smt.And(e.PathCondition, PayloadEquals(enc, e.Payload, payload)))))))).ToList(),
                    (enc, key, selected) => (plan = ExtractPlan(producer, selected, enc, key, requireOpen)) is not null,
                    out _);
                return plan;
            }
            catch (Exception ex) when (ex is EncodingUnsupportedException or SmtSolverException)
            {
                RestartSession();
                return null;
            }
        }

        private static string PayloadEquals(SymbolicEncoder enc, IReadOnlyDictionary<string, SVal> emitted, IReadOnlyDictionary<string, object?> payload)
        {
            var parts = new List<string>();
            foreach (var (name, value) in payload)
            {
                if (!emitted.TryGetValue(name, out var v)) return "false";
                parts.Add((v.Sort, value) switch
                {
                    (SSort.Bool, bool b) => b ? v.Term : Smt.Not(v.Term),
                    (SSort.Int, int i) => $"(= {v.Term} {Smt.Int(i)})",
                    (SSort.Real, _) when ExprEvaluator.IsNumeric(value) => MarkFp(enc, $"(fp.eq {v.Term} {Smt.Num(ExprEvaluator.ToDouble(value))})"),
                    (SSort.Str, string s) => $"(= {v.Term} {enc.Script.Lit(s)})",
                    _ => "false"
                });
            }
            return Smt.And(parts.ToArray());
        }

        private static string MarkFp(SymbolicEncoder enc, string term)
        {
            enc.Script.MarkUsesFp();
            return term;
        }

        /// <summary>
        /// Executes <paramref name="schedule"/> as one org execution on the runtime kernel: producer turns update their
        /// own instances, each actor-sent input must have been emitted earlier with the same payload, timers and
        /// reminders must be scheduled, and role-task responses must answer a pending assignment (with its bound hash).
        /// Returns the trace once a consumer turn's commit satisfies <paramref name="reached"/>.
        /// </summary>
        private List<CounterexampleStep>? RunOrg(Func<Committed, bool> reached, List<(PlannedTurn Turn, bool Consumer)> schedule,
            Dictionary<string, double> overrides)
        {
            var kernel = new OrgStepKernel(spec, overrides, enforceLocalInvariants: false);
            var states = new Dictionary<(string Actor, string Key), ActorInstanceState>();
            var emitted = new List<(string Sender, string Target, string MsgType, Dictionary<string, object?> Payload)>();
            var tasks = new List<(string Actor, string Key, string Role, string Task, string Hash)>();
            var timers = new Dictionary<(string Actor, string Key, string Kind, string Name), bool>();
            var trace = new List<CounterexampleStep>();
            bool qualify = schedule.Any(s => !s.Consumer);
            foreach (var (planned, consumer) in schedule)
            {
                var t = planned;
                var a = t.Actor;
                if (t.Handler.HandlerKind is "timer" or "reminder")
                {
                    var name = t.Handler.MsgType[(t.Handler.MsgType.IndexOf(':') + 1)..];
                    var slot = (a.Name, t.Instance, t.Handler.HandlerKind, name);
                    if (!timers.TryGetValue(slot, out var repeating)) return null;
                    if (!repeating) timers.Remove(slot);
                }
                else if (IsRoleTaskMessage(t.Handler))
                {
                    int i = tasks.FindIndex(x => x.Actor == a.Name && x.Key == t.Instance && x.Role == t.Sender && x.Task == t.Handler.MsgType);
                    if (!IsRoleSender(t.Sender) || i < 0) return null;
                    // The runtime materializes the response with the responding role and the assignment's bound hash.
                    t = t with { Payload = new(t.Payload, StringComparer.Ordinal) { ["hash"] = tasks[i].Hash, ["role"] = t.Sender } };
                    tasks.RemoveAt(i);
                }
                else if (!t.Open)
                {
                    int i = emitted.FindIndex(e => e.Sender == t.Sender && e.Target == a.Name && e.MsgType == t.Handler.MsgType &&
                        e.Payload.Count == t.Payload.Count && e.Payload.All(f => t.Payload.TryGetValue(f.Key, out var v) && Equals(v, f.Value)));
                    if (i < 0) return null;
                    emitted.RemoveAt(i);
                }
                var state = states.GetValueOrDefault((a.Name, t.Instance)) ?? ActorInstanceState.CreateInitial(a);
                if (Execute(kernel, t, state, $"e2e-{trace.Count}") is not var (commit, effects)) return null;
                states[(a.Name, t.Instance)] = commit.NewState;
                foreach (var effect in commit.Outbox)
                {
                    switch (effect)
                    {
                        case EmitMessageOutbox em when _messages.TryGetValue(em.MsgType, out var decl):
                            try { emitted.Add((a.Name, em.Target, em.MsgType, OrgValueTypes.CoercePayload(em.Payload, decl))); }
                            catch (OrgValueTypeException) { }
                            break;
                        case RoleTaskOutbox rt:
                            tasks.Add((a.Name, t.Instance, rt.RoleName, rt.TaskName, rt.BoundHash));
                            break;
                        case ScheduleTimerOutbox st: timers[(a.Name, t.Instance, "timer", st.TimerName)] = st.EveryDuration is not null; break;
                        case CancelTimerOutbox ct: timers.Remove((a.Name, t.Instance, "timer", ct.TimerName)); break;
                        case ScheduleReminderOutbox sr: timers[(a.Name, t.Instance, "reminder", sr.ReminderName)] = sr.EveryDuration is not null; break;
                        case CancelReminderOutbox cr: timers.Remove((a.Name, t.Instance, "reminder", cr.ReminderName)); break;
                    }
                }
                trace.Add(Step(t, commit.NewState, effects, qualify));
                if (consumer && reached(commit)) return trace;
            }
            return null;
        }
    }
}
