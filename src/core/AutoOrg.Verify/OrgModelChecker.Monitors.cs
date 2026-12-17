using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    private readonly record struct Slot(string Property, string Key);
    private sealed record MonitorFailure(Slot Slot, string Kind, string Reason);

    // Non-vacuity only: witness an actual world input, a commit opening the obligation and
    // the same key's queued progress turn. No bounded search result discharges induction.
    internal static bool WitnessRankedStart(OrgSpec spec, VerifyDecl verify, ActorDecl actor, ResponseAssertion rule, string progress)
    {
        var ctx = BuildContext(spec, verify, IntBound(verify, "MaxStates", 200_000));
        var inputs = new SuccessorBatch(ctx.MaxStates);
        var initial = BuildInitialState(spec, verify, ctx.Msgs);
        if (AdvanceMonitors(ctx, initial, null) is not null) return false;
        try { ExpandWorldInputs(ctx, initial, inputs); }
        catch (ExpansionException) { return false; } // No complete witness search; the rank stays unknown.
        foreach (var input in inputs.Steps)
        {
            var msg = input.Next.Mailbox.Single();
            if (msg.Target != actor.Name || msg.Sender == actor.Name || msg.MsgType == progress) continue;
            if (AdvanceMonitors(ctx, input.Next, input) is not null) continue;
            var turns = new SuccessorBatch(ctx.MaxStates);
            try { ExpandActorMessage(ctx, input.Next, 0, actor, turns); }
            catch (ExpansionException) { return false; }
            foreach (var step in turns.Steps)
            {
                if (step.Failure is not null || step.Event is not ActorTurnEvent { Outcome: TurnOutcome.Committed } turn) continue;
                var delivered = turn.Message.Payload;
                if (!ctx.Msgs[msg.MsgType].Fields.All(f => f.TypeName switch
                    {
                        "Id" => delivered[f.Name] is string,
                        "Int" => delivered[f.Name] is int,
                        "Bool" => delivered[f.Name] is bool,
                        _ => false
                    })) continue;
                if (AdvanceMonitors(ctx, step.Next, step) is not null ||
                    !step.Next.PendingResponses.ContainsKey(new(rule.Name, turn.Key))) continue;
                if (step.Next.Mailbox.Any(m => m.Target == actor.Name && m.Sender == actor.Name &&
                    m.MsgType == progress && OrgStepKernel.ResolveEntityKey(actor, m.Payload) == turn.Key))
                    return true;
            }
        }
        return false;
    }

    // Called on the initial state and on each successor, including during replay. A cloned world
    // carries its parent's history; no trigger timestamp enters the identity of an unbounded obligation.
    private static MonitorFailure? AdvanceMonitors(CheckerContext ctx, WorldState state, Successor? step)
    {
        foreach (var rule in ctx.Verify.Responses ?? [])
        foreach (var (key, instance) in state.ActorStates[rule.TargetCollection])
        {
            var slot = new Slot(rule.Name, key);
            var env = InstanceEnvironment(state, rule.QuantifierVar, key, instance);
            try
            {
                bool triggered = Evaluate(rule.Trigger);
                if (triggered) ctx.Cov?.Triggered(rule.Name, key);
                if (state.PendingResponses.TryGetValue(slot, out var remaining))
                    remaining--; // Keep the earliest deadline, even if P holds again.
                else if (triggered)
                    remaining = rule.WithinSteps;
                else
                    continue;

                if (Evaluate(rule.Response))
                    state.PendingResponses = state.PendingResponses.Remove(slot);
                else
                {
                    state.PendingResponses = state.PendingResponses.SetItem(slot, remaining);
                    if (remaining == 0)
                        return new(slot, "TemporalDeadline", $"no response within {rule.WithinSteps} steps");
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                return new(slot, "TemporalEvaluation", ex.Message);
            }

            bool Evaluate(Expr expr) => ExprEvaluator.Evaluate(expr, env) is bool result
                ? result : throw new InvalidOperationException($"Expected a boolean for `{AorgSyntax.Print(expr)}`.");
        }

        if (step is null || ctx.Verify.Precedences is not { Count: > 0 } rules) return null;
        // A commit is atomic: an emission from this step cannot authorize another in the same step.
        var prior = state.Prerequisites;
        foreach (var (message, payload) in Emissions(step))
        foreach (var rule in rules)
        {
            if (message != rule.Message && message != rule.Prerequisite) continue;
            var tuple = new StringBuilder();
            string FieldType(string fname)
            {
                if (ctx.Msgs.TryGetValue(message, out var md))
                    return md.Fields.First(f => f.Name == fname).TypeName;
                if (ctx.RoleTaskDecls.TryGetValue(message, out var rt))
                {
                    if (fname is "role" or "principal") return "Str";
                    if (fname == "hash") return "Hash";
                    if (rt.ResponseFields.FirstOrDefault(f => f.Name == fname) is { } rf) return rf.TypeName;
                    foreach (var a in ctx.Actors.Values)
                        if (a.KeyBy?.Name == fname) return a.KeyBy.TypeName;
                }
                return "Str";
            }
            foreach (var field in rule.Matching)
            {
                var type = FieldType(field);
                var value = OrgValueTypes.Coerce(payload.GetValueOrDefault(field), type);
                bool valid = type switch
                {
                    "Int" => value is int,
                    "Float" => value is double d && double.IsFinite(d),
                    "Bool" => value is bool,
                    _ => value is string
                };
                if (!valid)
                    return new(new(rule.Name, tuple.ToString()), "TemporalEvaluation", $"missing or invalid {message}.{field}");
                if (tuple.Length > 0) tuple.Append(", ");
                tuple.Append(field).Append('=');
                AppendValue(tuple, value is double zero && zero == 0 ? 0d : value, null);
            }
            var slot = new Slot(rule.Name, tuple.ToString());
            if (message == rule.Message)
            {
                ctx.Cov?.Triggered(rule.Name, slot.Key);
                if (!prior.Contains(slot))
                    return new(slot, "TemporalPrecedence", $"no matching {rule.Prerequisite} in a strictly earlier step");
            }
            if (message == rule.Prerequisite) state.Prerequisites = state.Prerequisites.Add(slot);
        }
        return null;
    }

    private static IEnumerable<(string Type, IReadOnlyDictionary<string, object?> Payload)> Emissions(Successor step)
    {
        switch (step.Event)
        {
            case WorldInputEvent world:
                yield return (world.Message.MsgType, world.Message.Payload);
                break;
            case AgentEmitEvent agent:
                yield return (agent.Emitted.MsgType, agent.Emitted.Payload);
                break;
            case RoleTaskEvent { Decision: "respond" }:
                var respMsg = step.Next.Mailbox[^1];
                yield return (respMsg.MsgType, respMsg.Payload);
                break;
        }
        foreach (var effect in step.Outbox ?? [])
            if (effect is EmitMessageOutbox emit) yield return (emit.MsgType, emit.Payload);
    }

    private static ViolationExplanation ExplainMonitor(VerifyDecl verify, MonitorFailure failure, IReadOnlyList<VerificationStep> trace)
    {
        var slot = failure.Slot;
        var bindings = new Dictionary<string, string>();
        if (verify.Responses?.FirstOrDefault(r => r.Name == slot.Property) is { } rule)
        {
            int triggerStep = trace.Count;
            while (triggerStep > 0 && trace[triggerStep - 1].Context is BfsStepContext step && step.Prev.PendingResponses.ContainsKey(slot))
                triggerStep--;
            if (failure.Kind != "TemporalEvaluation")
            {
                bindings["trigger step"] = triggerStep.ToString();
                if (trace.LastOrDefault()?.Context is BfsStepContext last)
                {
                    var fields = last.Next.ActorStates[rule.TargetCollection][slot.Key];
                    var env = InstanceEnvironment(last.Next, rule.QuantifierVar, slot.Key, fields);
                    foreach (var (name, value) in Bindings(rule.Response, env)) bindings[name] = value;
                }
            }
            var expression = $"whenever {AorgSyntax.Print(rule.Trigger)} eventually {AorgSyntax.Print(rule.Response)}"
                + (rule.WithinSteps is int n ? $" within {n} steps" : "");
            return new(rule.Name, expression, AorgSourceMap.Get(rule), $"{rule.TargetCollection}[{slot.Key}]", bindings);
        }
        var p = verify.Precedences!.First(p => p.Name == slot.Property);
        bindings["emission step"] = trace.Count.ToString();
        return new(p.Name, $"{p.Message} must_be_preceded_by {p.Prerequisite} matching {string.Join(", ", p.Matching)}",
            AorgSourceMap.Get(p), $"{p.Message}[{slot.Key}]", bindings);
    }

    // Each product state already has a shortest prefix. Restrict only the loop, not the
    // prefix or the enabled classes, to states still owing this exact property/key pair.
    private sealed record PendingWitness(MonitorFailure Failure, List<(int From, int To, int Class)> Path, int LoopStart);

    private static PendingWitness? FindPendingWitness(StateGraph graph)
    {
        PendingWitness? best = null;
        foreach (var (slot, nodes) in graph.Pending)
        {
            var pending = nodes.ToHashSet();
            foreach (var component in StronglyConnectedComponents(nodes, u => graph.Edges[u].Where(e => pending.Contains(e.To)).Select(e => e.To)))
            {
                int entry = component.Min();
                if (component.Count == 1 && !graph.Edges[entry].Any(e => e.To == entry)) continue;
                var loop = FairLoop(graph, component.ToHashSet(), entry);
                if (loop is null) continue;
                var prefix = graph.PathTo(entry);
                if (best is null || prefix.Count + loop.Count < best.Path.Count)
                    best = new(new(slot, "TemporalLiveness", $"response stays pending on a weakly fair loop from step {prefix.Count + 1}"),
                        [.. prefix, .. loop], prefix.Count);
            }
        }
        return best;
    }
}
