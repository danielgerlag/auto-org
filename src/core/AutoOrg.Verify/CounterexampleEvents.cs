namespace AutoOrg.Verify;

/// <summary>
/// Replayable description of one counterexample transition. <see cref="VerificationStep.Principal"/> and
/// <see cref="VerificationStep.Action"/> are for people; this is for tools that re-run the step against a runtime.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(TraceEventJsonConverter))]
public abstract record TraceEvent
{
    /// <summary>
    /// This step spent (or ran an agent) after another request (correlation) had already spent. Budgets, spend and
    /// agent steps are per correlation, so a replay that runs every input in one correlation cannot reproduce it.
    /// </summary>
    public bool OtherRequestsSpent { get; init; }
}

/// <summary>A message as the checker saw it. <c>Payload</c> values are strings, ints, doubles, bools or string sets.</summary>
public sealed record TraceMessage(string Sender, string Target, string MsgType, IReadOnlyDictionary<string, object?> Payload);

/// <summary>
/// What one pre-commit effect returned during an actor turn, in the order the kernel asked for it.
/// <c>Kind</c> is <c>judge</c>, <c>tool</c>, <c>extern</c> or <c>decision</c>; <c>Name</c> is the judge, <c>tool.op</c>,
/// extern or decision name. Judge values are the cell the checker chose (<c>status</c> plus one entry per question).
/// <c>Tunables</c> is the tunable assignment (keyed <c>Decision#i</c>) that produced a decision value, when it had tunables.
/// </summary>
public sealed record EffectResult(string Kind, string Name, object? Value, IReadOnlyDictionary<string, double>? Tunables = null);

/// <summary>How an actor turn ended. <c>Suspended</c> means a reentrant turn yielded at a pre-commit effect.</summary>
public enum TurnOutcome { Committed, GuardBlocked, Suspended, Dropped, Stashed }

/// <summary>A world input.</summary>
public sealed record WorldInputEvent(string ExternalName, TraceMessage Message) : TraceEvent;

/// <summary>An actor handled <c>Message</c>. Timer and reminder ticks use <see cref="TickEvent"/>.</summary>
public sealed record ActorTurnEvent(string Actor, string Key, TraceMessage Message, IReadOnlyList<EffectResult> Effects, TurnOutcome Outcome) : TraceEvent;

/// <summary>A suspended reentrant turn resumed; <c>Effects</c> starts with the result of the effect it was waiting for.</summary>
public sealed record ActorResumeEvent(string Actor, string Key, TraceMessage Message, IReadOnlyList<EffectResult> Effects, TurnOutcome Outcome) : TraceEvent
{
    /// <summary>Zero-based position in suspension order, to distinguish concurrent copies of the same input.</summary>
    public int? SuspendedIndex { get; init; }
}

/// <summary>A timer or reminder fired (or, for an ephemeral timer, was lost: <c>Lost</c> with no effects).</summary>
public sealed record TickEvent(string Actor, string Key, string Name, bool IsReminder, bool Lost, IReadOnlyList<EffectResult> Effects, TurnOutcome Outcome) : TraceEvent;

/// <summary>
/// One agent emit. <c>Emitted.Target</c> may be <c>External</c>. <c>ActivationContinues</c> means the same activation
/// emits again later in the trace; <c>Turn</c> is the 0-based emit index within the activation.
/// </summary>
public sealed record AgentEmitEvent(string Agent, TraceMessage Inbound, TraceMessage Emitted, int Turn, double ToolSpendUsd, bool ActivationContinues) : TraceEvent;

/// <summary>
/// An agent activation ended in escalation. <c>Reason</c> is <c>voluntary</c>, <c>max_agent_steps</c>, or
/// <c>budget:&lt;BudgetName&gt;</c> (then <c>Role</c> is null when the budget halts instead of escalating).
/// <c>ToolSpendUsd</c> is what a voluntary escalation spent on priced tool calls before giving up.
/// </summary>
public sealed record AgentEscalateEvent(string Agent, TraceMessage Inbound, int Turn, string? Role, string Reason) : TraceEvent
{
    public double ToolSpendUsd { get; init; }

}

/// <summary>
/// A role resolved a pending role task. <c>Decision</c> is <c>respond</c>, <c>expire</c> (SLA expiry),
/// or <c>escalate</c> (SLA timeout handed the task to <c>EscalatedTo</c>).
/// </summary>
public sealed record RoleTaskEvent(
    string Role,
    string Actor,
    string Key,
    string TaskName,
    string BoundHash,
    string Decision,
    string? EscalatedTo,
    IReadOnlyDictionary<string, object?>? Response = null) : TraceEvent;

public sealed partial record VerificationStep
{
    /// <summary>Structured, replayable form of this step (null for steps produced by engines that don't record one).</summary>
    public TraceEvent? Event { get; init; }
}
