using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>What an actor turn records. Turns that another host runs (such as Orleans grains) are recorded here too, so they look the same.</summary>
internal sealed class ActorTurnLog(OrgEventLog events, JsonlReplayRecorder? recorder, ShadowEvaluationRunner? shadow)
{
    /// <summary>Whether <see cref="Decided"/> needs the state from before the turn.</summary>
    public bool Shadows => shadow is not null;

    /// <summary>
    /// Writes a turn to the replay log and compares it with the shadow candidate. Call it before the turn commits or its effects
    /// go out, and while a stateful turn still holds the actor, so the replay log keeps the order of the turns.
    /// </summary>
    public void Decided(
        OrgEnvelope env, string actorName, string key, string lawSha256, ActorInstanceState? before, IReadOnlyList<object?> effectResults,
        IReadOnlyList<ActorInstanceState> rebasedStates, StepOutcome outcome)
    {
        recorder?.RecordActorTurn(env, effectResults);
        if (before is not null
            && shadow?.EvaluateTurn(lawSha256, actorName, key, before, env, effectResults, outcome, rebasedStates) is { Diverged: true } record)
            events.RecordFlight(env.CorrelationId, $"Shadow:{actorName}[{key}]", "SHADOW_DIVERGED",
                $"primary={record.PrimaryOutcome} shadow={record.ShadowOutcome}");
    }

    public void Started(OrgEnvelope env, string actorName)
        => events.EmitNodeStatus(env.CorrelationId, actorName, "active", $"on {env.MsgType}");

    /// <summary>Records a finished turn that another host ran and committed.</summary>
    public void FinishedElsewhere(OrgEnvelope env, ActorDecl actor, string key, StepOutcome outcome, long elapsedMs)
    {
        if (actor.IsStateless)
        {
            FinishedStateless(env, actor.Name, outcome, elapsedMs);
            return;
        }
        if (outcome is Committed turn) DecisionsEvaluated(env.CorrelationId, actor.Name, turn);
        Finished(env, actor.Name, key, outcome, elapsedMs);
    }

    public void DecisionsEvaluated(string corrId, string actorName, Committed turn)
    {
        foreach (var decision in turn.DecisionsEvaluated)
        {
            events.EmitPacket(corrId, actorName, decision.DecisionName, "decide", "decide");
            events.EmitNodeStatus(corrId, decision.DecisionName, "success", $"=> {decision.ResultSummary}");
            events.RecordFlight(corrId, $"Decision:{decision.DecisionName}", "DECISION_EVAL", $"=> {decision.ResultSummary}");
        }
    }

    public void Finished(OrgEnvelope env, string actorName, string key, StepOutcome outcome, long elapsedMs)
    {
        var corrId = env.CorrelationId;
        var principal = $"{actorName}[{key}]";
        switch (outcome)
        {
            case DuplicateEnvelopeIgnored duplicate:
                events.EmitNodeStatus(corrId, actorName, "idle", "dedup-ignored");
                events.RecordFlight(corrId, principal, "ACTOR_DEDUP", $"ignored duplicate envelope {duplicate.EnvelopeId}");
                break;
            case GuardBlocked blocked:
                events.EmitNodeStatus(corrId, actorName, "blocked", "guard-blocked");
                events.RecordFlight(corrId, principal, "ACTOR_GUARD_BLOCK", blocked.Detail, elapsedMs);
                break;
            case Stashed stashed:
                events.EmitNodeStatus(corrId, actorName, "waiting_role", $"stashed {env.MsgType}");
                events.RecordFlight(corrId, principal, "ACTOR_STASHED", stashed.Detail, elapsedMs);
                break;
            case ContractViolation violation:
                events.EmitNodeStatus(corrId, actorName, "error", violation.Code);
                events.RecordFlight(corrId, principal, "CONTRACT_VIOLATION", $"{violation.Code}: {violation.Detail}", elapsedMs);
                break;
            case Committed committed:
                if (events.HasSignalObservers)
                    events.EmitSignal("actor_state", corrId, new { actorName, key, state = committed.NewState.SnapshotForSerialization() });
                events.EmitNodeStatus(corrId, actorName, "idle", $"{elapsedMs}ms");
                events.RecordFlight(corrId, principal, "ACTOR_TURN", $"on {env.MsgType} from {env.Sender}", elapsedMs);
                break;
        }
    }

    public void FinishedStateless(OrgEnvelope env, string actorName, StepOutcome outcome, long elapsedMs)
    {
        var (kind, detail) = outcome switch
        {
            GuardBlocked blocked => ("ACTOR_GUARD_BLOCK", blocked.Detail),
            ContractViolation violation => ("CONTRACT_VIOLATION", $"{violation.Code}: {violation.Detail}"),
            Committed => ("ACTOR_TURN", $"on {env.MsgType} from {env.Sender}"),
            _ => (null, "")
        };
        if (kind is not null) events.RecordFlight(env.CorrelationId, $"{actorName}[stateless]", kind, detail, elapsedMs);
    }
}
