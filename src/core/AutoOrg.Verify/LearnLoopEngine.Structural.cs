using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// Result of a structural counterfactual replay. <c>Inconclusive</c> maps correlation ids to the reason the recorded
/// history cannot determine what the replayed org would have done (missing effect results, a human response from a
/// role the org never asked, a runaway cascade). Callers must treat any inconclusive correlation as missing evidence.
/// </summary>
public sealed record StructuralReplayReport(
    double Score,
    int TotalLabeled,
    int Matches,
    int ContractViolations,
    int Turns,
    IReadOnlyDictionary<string, string> Outcomes,
    IReadOnlyDictionary<string, string> Inconclusive,
    IReadOnlyList<string> Violations);

public static partial class LearnLoopEngine
{
    /// <summary>
    /// Replays recorded history through <paramref name="spec"/>, regenerating its internal routing instead of trusting
    /// recorded internal deliveries, so a structurally different org (other routes, delegates, reviewers) can be scored
    /// against the same frozen labels.
    /// <list type="bullet">
    /// <item>Recorded deliveries from an actor of <paramref name="spec"/> are not replayed. Messages the replayed org emits
    /// to its own actors are delivered instead, reusing the effect results recorded for the same correlation, target and
    /// message type.</item>
    /// <item>Recorded role-task responses (and timeouts) are only delivered when the replayed org asked that role for that task on that
    /// correlation; a response nobody asked for never happened counterfactually. When the org asks a different role than
    /// the one whose answer was recorded, the outcome is unknown and the correlation is inconclusive.</item>
    /// <item>Every other recorded envelope (external ingress, timers) is replayed in order with its recorded effect results.
    /// A turn that needs a pre-commit effect result that was never recorded makes its correlation inconclusive.</item>
    /// </list>
    /// A correlation's outcome is the status (or message type) of the last message it emitted to <c>External</c>, else its
    /// last decision result.
    /// </summary>
    public static StructuralReplayReport ReplayStructural(
        OrgSpec spec,
        IReadOnlyList<ReplayTraceRecord> traces,
        IReadOnlyList<FrozenEvalLabel> labels,
        IReadOnlyDictionary<string, double>? tunables = null,
        int maxTurnsPerStimulus = 1_000)
    {
        var actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var tasks = spec.RoleTaskDecls.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var effectiveTunables = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (k, b) in OrgBindingsLoader.ExtractTunableBounds(spec))
            effectiveTunables[k] = Math.Clamp(tunables is not null && tunables.TryGetValue(k, out var v) ? v : b.DefaultVal, b.MinVal, b.MaxVal);
        var kernel = new OrgStepKernel(spec, effectiveTunables);

        var recordedInternalEffects = new Dictionary<(string, string, string), Queue<List<object?>?>>();
        var recordedResponders = new Dictionary<(string Corr, string Task), HashSet<string>>();
        foreach (var t in traces)
        {
            if (actors.ContainsKey(t.Sender))
            {
                var key = (t.CorrelationId, t.Target, t.MsgType);
                if (!recordedInternalEffects.TryGetValue(key, out var q)) recordedInternalEffects[key] = q = new();
                q.Enqueue(t.EffectResults);
            }
            else if (RoleTaskReply(t, tasks) is { } reply)
            {
                var key = (t.CorrelationId, reply.Task);
                if (!recordedResponders.TryGetValue(key, out var set)) recordedResponders[key] = set = new(StringComparer.Ordinal);
                set.Add(reply.Role);
            }
        }

        var states = new Dictionary<string, ActorInstanceState>(StringComparer.Ordinal);
        var asked = new Dictionary<(string Corr, string Task), HashSet<string>>();
        var lastExternal = new Dictionary<string, string>(StringComparer.Ordinal);
        var lastDecision = new Dictionary<string, string>(StringComparer.Ordinal);
        var inconclusive = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var violationDetails = new List<string>();
        int violations = 0, turns = 0, emitSeq = 0;

        foreach (var entry in traces)
        {
            if (actors.ContainsKey(entry.Sender)) continue;
            if (RoleTaskReply(entry, tasks) is { } reply
                && (!asked.TryGetValue((entry.CorrelationId, reply.Task), out var askedRoles) || !askedRoles.Contains(reply.Role)))
                continue;

            var payload = entry.Payload.ToDictionary(p => p.Key, p => Unwrap(p.Value), StringComparer.Ordinal);
            var cascade = new Queue<(OrgEnvelope Env, List<object?>? Effects)>();
            cascade.Enqueue((new OrgEnvelope(entry.EnvelopeId, entry.CorrelationId, entry.Sender, entry.Target, entry.MsgType, payload),
                entry.EffectResults));
            int budget = maxTurnsPerStimulus;

            while (cascade.Count > 0)
            {
                var (env, effects) = cascade.Dequeue();
                if (!actors.TryGetValue(env.Target, out var actor)) continue;
                if (--budget < 0)
                {
                    inconclusive.TryAdd(env.CorrelationId, $"cascade exceeded {maxTurnsPerStimulus} turns");
                    break;
                }
                turns++;
                var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
                var skey = $"{actor.Name}::{key}";
                if (!states.TryGetValue(skey, out var st)) st = ActorInstanceState.CreateInitial(actor);

                StepOutcome step;
                try
                {
                    var session = kernel.BeginTurn(actor, key, st, env);
                    step = session.Advance();
                    int idx = 0;
                    while (step is NeedPreCommitEffect need)
                    {
                        if (effects is null || idx >= effects.Count)
                        {
                            inconclusive.TryAdd(env.CorrelationId,
                                $"{actor.Name} on {env.MsgType} needs an unrecorded {need.Effect.GetType().Name} result");
                            step = null!;
                            break;
                        }
                        step = session.Resume(need.ContinuationId, Unwrap(effects[idx++]));
                    }
                }
                catch (OrgAclDeniedException)
                {
                    continue;
                }

                switch (step)
                {
                    case Committed c:
                        states[skey] = c.NewState;
                        if (c.DecisionsEvaluated.Count > 0) lastDecision[env.CorrelationId] = c.DecisionsEvaluated[^1].ResultSummary;
                        foreach (var effect in c.Outbox)
                        {
                            switch (effect)
                            {
                                case EmitMessageOutbox em when actors.ContainsKey(em.Target):
                                    var queueKey = (env.CorrelationId, em.Target, em.MsgType);
                                    var recorded = recordedInternalEffects.TryGetValue(queueKey, out var q) && q.Count > 0 ? q.Dequeue() : null;
                                    cascade.Enqueue((new OrgEnvelope($"{env.EnvelopeId}#replay{++emitSeq}", env.CorrelationId, actor.Name,
                                        em.Target, em.MsgType, em.Payload, env.RootEnvelopeId ?? env.EnvelopeId), recorded));
                                    break;
                                case EmitMessageOutbox em when em.Target == "External":
                                    lastExternal[env.CorrelationId] = em.Payload.TryGetValue("status", out var s) && s is not null
                                        ? s.ToString()!
                                        : em.MsgType;
                                    break;
                                case RoleTaskOutbox rt:
                                    if (!asked.TryGetValue((env.CorrelationId, rt.TaskName), out var roles))
                                        asked[(env.CorrelationId, rt.TaskName)] = roles = new(StringComparer.Ordinal);
                                    roles.Add(rt.RoleName);
                                    break;
                            }
                        }
                        foreach (var unstashed in c.UnstashedToReplay) cascade.Enqueue((unstashed, null));
                        break;
                    case Stashed s:
                        states[skey] = s.UpdatedState;
                        break;
                    case ContractViolation v:
                        violations++;
                        violationDetails.Add($"{env.CorrelationId}: {actor.Name} on {env.MsgType}: {v.Code} {v.Detail}");
                        break;
                }
            }
        }

        foreach (var ((corr, task), roles) in asked)
        {
            if (recordedResponders.TryGetValue((corr, task), out var responders) && !responders.Overlaps(roles))
                inconclusive.TryAdd(corr,
                    $"asks {string.Join("/", roles.Order(StringComparer.Ordinal))} for {task}, but only responses from {string.Join("/", responders.Order(StringComparer.Ordinal))} were recorded");
        }

        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var corr in lastDecision.Keys.Concat(lastExternal.Keys).Distinct(StringComparer.Ordinal))
            outcomes[corr] = lastExternal.TryGetValue(corr, out var ext) ? ext : lastDecision[corr];

        double totalWeight = labels.Sum(l => Math.Max(0.0, l.Weight));
        double matchedWeight = 0.0;
        int matches = 0;
        foreach (var lbl in labels)
        {
            if (outcomes.TryGetValue(lbl.CorrelationId, out var actual)
                && string.Equals(actual, lbl.ExpectedVerdict, StringComparison.OrdinalIgnoreCase))
            {
                matches++;
                matchedWeight += Math.Max(0.0, lbl.Weight);
            }
        }

        return new StructuralReplayReport(
            totalWeight > 0 ? Math.Round(matchedWeight / totalWeight, 6) : 0.0,
            labels.Count,
            matches,
            violations,
            turns,
            outcomes,
            inconclusive,
            violationDetails);
    }

    /// <summary>The task and role of a recorded role-task response or timeout, else null.</summary>
    private static (string Task, string Role)? RoleTaskReply(ReplayTraceRecord entry, IReadOnlySet<string> tasks)
    {
        var prefix = OrgStepKernel.RoleTaskTimeoutMsgType("");
        var task = tasks.Contains(entry.MsgType) ? entry.MsgType
            : entry.MsgType.StartsWith(prefix, StringComparison.Ordinal) ? entry.MsgType[prefix.Length..]
            : null;
        if (task is null) return null;
        var role = entry.Payload.TryGetValue("role", out var r) && Unwrap(r) is string s && s.Length > 0 ? s : entry.Sender;
        return (task, role);
    }
}
