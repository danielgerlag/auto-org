using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// An agent with the declarations of the bundle that published it. Agent turns can span a hot-swap, so a turn reads
/// these instead of the engine's current bundle.
/// </summary>
internal sealed record AgentBinding(
    AgentDecl Agent,
    OrgSpec Spec,
    IReadOnlyDictionary<string, DecisionDecl> Decisions,
    IReadOnlyDictionary<string, MsgDecl> Messages)
{
    public static Dictionary<string, AgentBinding> BindAll(OrgSpec spec, IReadOnlyDictionary<string, MsgDecl> messages)
    {
        var decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        return spec.Agents.ToDictionary(a => a.Name, a => new AgentBinding(a, spec, decisions, messages), StringComparer.Ordinal);
    }
}

/// <summary>One message delivered to one agent: everything a turn is given.</summary>
internal sealed record AgentActivation(
    AgentBinding Binding,
    string LawSha256,
    string CorrelationId,
    string EnvelopeId,
    string Sender,
    string MsgType,
    IReadOnlyDictionary<string, object?> Payload)
{
    public AgentDecl Agent => Binding.Agent;
    public OrgSpec Spec => Binding.Spec;
    public IReadOnlyDictionary<string, DecisionDecl> Decisions => Binding.Decisions;
    public IReadOnlyDictionary<string, MsgDecl> Messages => Binding.Messages;

    /// <summary>The conversation this activation continues, or null for an agent without <c>agent Name[field]</c>.</summary>
    public string? ThreadKey => string.IsNullOrWhiteSpace(Agent.ThreadByField)
        ? null
        : Payload.TryGetValue(Agent.ThreadByField, out var value) && value?.ToString() is { } key && !string.IsNullOrWhiteSpace(key)
            ? key
            : CorrelationId;
}

/// <summary>
/// The part of the surrounding delivery one agent turn depends on. The delivery layer creates one per activation, so
/// the turn never sees how envelopes are queued, scheduled, retried or attributed.
/// </summary>
internal interface IAgentTurnDelivery
{
    /// <summary>True when the caller retries a failed turn, so a transient model failure must be thrown to it.</summary>
    bool RetriesFailedTurn { get; }

    /// <summary>
    /// Throws when the message is too old to run the turn again, because an earlier run may have called tools. Call it once
    /// all locks are held: waiting for them can outlast the retry window.
    /// </summary>
    void CheckRetryWindow();

    /// <summary>
    /// Accepts an emit and attributes it to the root being processed. It is delivered after the turn. False when it exceeded
    /// <c>[delivery] max_hops</c> and was dropped.
    /// </summary>
    bool Emit(OrgEnvelope envelope);

    /// <summary>
    /// Releases the agent's target-concurrency permit, then delivers the held emits in order. The permit goes first so
    /// a self-emit or a cyclic A -> B -> A route with <c>max_concurrency = 1</c> cannot wait on its own permit.
    /// </summary>
    Task ReleaseTargetAndDeliverEmitsAsync(CancellationToken ct);
}
