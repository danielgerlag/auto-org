using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>An actor delivery offered to <see cref="OrgFabricEngine.ClusterActorForwarder"/>.</summary>
/// <param name="ReceiverCommitOnly">The owner may answer at its commit; it then delivers the committed batch itself.</param>
/// <param name="IngressRoot">The envelope is the root of a public ingress request, so the owner applies <c>[ingress] max_waiters_per_key</c>.</param>
/// <param name="InboxRoot">The envelope is the root of an inbox handoff at receiver-commit: the owner also completes the inbox entry.</param>
/// <param name="InboxRootEnvelopeId">The inbox entry whose cascade this hop belongs to, for output attribution.</param>
/// <param name="AwaitCascade">The owner must answer only after its whole cascade drained, including hops it forwards.</param>
/// <param name="HopCount">Hops so far, for <c>[delivery] max_hops</c>.</param>
/// <param name="FirstFailedAtUtc">
/// When the stored delivery above this one first failed. Once its retry window is over, a stateless actor must not call tools
/// for it. Null when it hasn't failed.
/// </param>
public sealed record ActorForwardRequest(
    string ActorName,
    string Key,
    OrgEnvelope Envelope,
    bool ReceiverCommitOnly,
    bool IngressRoot,
    bool InboxRoot,
    string? InboxRootEnvelopeId,
    bool AwaitCascade,
    int HopCount,
    DateTimeOffset? FirstFailedAtUtc = null);

/// <summary>What the owner reported for a forwarded delivery.</summary>
/// <param name="Outcome">Its <see cref="InboxOutcome"/>, or null when it only reported success.</param>
public sealed record ActorForwardResult(string? Outcome = null, string? ExecutedPod = null);

/// <summary>Sends one envelope to its receiver: an actor here or on its owner pod, an agent, or the outside world.</summary>
internal sealed class EnvelopeRouter(
    ActorInstances instances,
    ActorTurnRunner actorTurns,
    AgentTurnRunner agentTurns,
    BatchDelivery batches,
    InternalDeliveryController flow,
    IngressAdmissionController admission,
    CorrelationFiles files,
    EnclosingDelivery enclosing,
    OrgEventLog events,
    Func<ExternalOutputEvent, CancellationToken, Task> deliverOutput)
{
    public Func<ActorForwardRequest, CancellationToken, Task<ActorForwardResult?>>? Forwarder { get; set; }
    public bool ForwardStatelessActors { get; set; }
    public Action<OrgEnvelope, Func<CancellationToken, Task>>? OnScheduled { get; set; }

    /// <summary>Routes an envelope produced inside the organization, or hands it to <see cref="OnScheduled"/> to be routed later.</summary>
    public Task SendAsync(OrgEnvelope env, DeliveryContext context, CancellationToken ct)
        => TrySchedule(env, context.HopCount) ? Task.CompletedTask : RouteAsync(env, context, ct);

    /// <summary>
    /// Hands <paramref name="env"/> to the scheduler hook, if one is set. External outputs are never scheduled. The hook can
    /// dispatch it from any async flow, so its hop count and root are passed along rather than read from that flow.
    /// </summary>
    public bool TrySchedule(OrgEnvelope env, int hopCount)
    {
        if (env.Target == "External" || OnScheduled is not { } schedule) return false;
        schedule(env, ct =>
        {
            var context = enclosing.Begin();
            context = context with { HopCount = hopCount, InboxRoot = env.RootEnvelopeId ?? context.InboxRoot };
            return batches.RunCascadeAsync(context, () => RouteAsync(env, context, ct), ct);
        });
        return true;
    }

    public async Task RouteAsync(OrgEnvelope env, DeliveryContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var version = instances.Current;
        var actor = version.Actors.GetValueOrDefault(env.Target);
        var agent = actor is null ? version.Agents.GetValueOrDefault(env.Target) : null;

        context = context with { HopDepth = context.HopDepth + 1 };
        enclosing.Enter(context);
        RecordDepth(env, actor, context);
        using var activity = StartActivity(version.Spec.Name, env, context.HopDepth,
            actor is not null ? "actor" : agent is not null ? "agent" : env.Target == "External" ? "external" : "unknown");

        if (actor is null && agent is null && env.Target != "External")
        {
            events.RecordEmitTargetRemoved(version.Spec.Name, env.CorrelationId, env.Sender, env.Target, env.MsgType);
            throw new UnknownEmitTargetException(env.Target, env.Sender, env.MsgType, env.CorrelationId);
        }

        // Payloads arrive as JSON from ingress, stored batches and other pods, so restore their declared types.
        env = OrgValueTypes.CoerceEnvelope(env, version.Messages);
        if (actor is not null)
        {
            files.RegisterEnvelope(env, version.Messages);
            await RouteToActorAsync(actor, env, context, ct).ConfigureAwait(false);
        }
        else if (agent is not null)
        {
            files.RegisterEnvelope(env, version.Messages);
            await RouteToAgentAsync(agent, version.Bundle.LawSha256, env, context, ct).ConfigureAwait(false);
        }
        else
        {
            await deliverOutput(new ExternalOutputEvent(
                DateTimeOffset.UtcNow, env.EnvelopeId, env.CorrelationId, env.Sender, env.MsgType,
                new Dictionary<string, object?>(env.Payload, StringComparer.Ordinal), env.RootEnvelopeId ?? context.InboxRoot), ct).ConfigureAwait(false);
        }
    }

    private async Task RouteToActorAsync(ActorDecl actor, OrgEnvelope env, DeliveryContext context, CancellationToken ct)
    {
        // Stateless actors run on the pod that received the message, unless the host places them itself.
        if (actor.IsStateless && !(ForwardStatelessActors && Forwarder is not null))
        {
            if (!await actorTurns.RunStatelessAsync(actor, env, context, batch => batches.DeliverAsync(batch, context, ct), ct).ConfigureAwait(false))
                await RouteAsync(env, context with { HopDepth = context.HopDepth - 1 }, ct).ConfigureAwait(false);
            return;
        }

        var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
        if (await TryForwardAsync(actor, key, env, context, ct).ConfigureAwait(false)) return;
        if (await actorTurns.RunAsync(actor, key, env, context, ct).ConfigureAwait(false) is not { } committed) return;
        if (context.Committed is { } later) later.Add(committed);
        else await batches.DeliverAsync(committed, context, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryForwardAsync(ActorDecl actor, string key, OrgEnvelope env, DeliveryContext context, CancellationToken ct)
    {
        if (Forwarder is not { } forward) return false;
        // A stateful actor would ignore a message it already handled.
        if (actor.IsStateless) context.CheckWindow?.Invoke();
        var commitOnly = context.Committed is not null && !context.AwaitForwardedCascade;
        var inboxRoot = commitOnly && context.Handoff?.IsRoot(env.EnvelopeId) == true;
        var result = await forward(new ActorForwardRequest(
            actor.Name, key, env, commitOnly, context.IngressRoot, inboxRoot, context.InboxRoot,
            context.AwaitForwardedCascade, context.HopCount, context.FailingSince?.Invoke()), ct).ConfigureAwait(false);
        if (result is null) return false;

        context.Handoff?.Report(env.EnvelopeId,
            string.IsNullOrWhiteSpace(result.Outcome) ? InboxOutcome.Committed : result.Outcome, result.ExecutedPod);
        if (inboxRoot) context.Handoff!.CascadeOnOwner = true;
        return true;
    }

    private async Task RouteToAgentAsync(AgentBinding agent, string lawSha256, OrgEnvelope env, DeliveryContext context, CancellationToken ct)
    {
        using var targetPermit = await flow.AcquireTargetPermitOrDeferAsync(
            env.Target, context.DefersWhenBusy, context.Retry, ct).ConfigureAwait(false);
        var activation = new AgentActivation(agent, lawSha256, env.CorrelationId, env.EnvelopeId, env.Sender, env.MsgType, env.Payload);
        // Reserve a public request's place in the conversation's queue, so a full queue sheds it before any budget or model work.
        using var ingressWait = context.IngressRoot && agentTurns.FindConversationLock(activation) is { } conversation
            ? admission.EnterKeyWait(conversation.Name, conversation.IsBusy)
            : null;
        var outcome = await agentTurns.RunAsync(
            activation, new AgentTurnDelivery(
                this, context, env.RootEnvelopeId ?? context.InboxRoot ?? env.EnvelopeId, targetPermit), ingressWait, ct).ConfigureAwait(false);
        context.Handoff?.Report(env.EnvelopeId, outcome);
    }

    /// <summary>
    /// The hop count of an agent's message, or null when it exceeds <c>[delivery] max_hops</c> and is dropped. Only a message to
    /// another agent adds a hop. In a cycle through an actor, the actor's emits are counted.
    /// </summary>
    public int? FindAgentHop(OrgEnvelope env, DeliveryContext context)
    {
        var version = instances.Current;
        if (version.Actors.ContainsKey(env.Target) || !version.Agents.ContainsKey(env.Target)) return context.HopCount;
        var hop = context.HopCount + 1;
        if (!flow.IsHopLimitExceeded(hop)) return hop;
        events.RecordHopLimitExceeded(env.CorrelationId, $"Agent:{env.Sender}", env.MsgType, env.Target, hop, flow.Binding.MaxHops);
        return null;
    }

    private void RecordDepth(OrgEnvelope env, ActorDecl? actor, DeliveryContext context)
    {
        context.Cascade.Record(context.HopDepth);
        var version = actor is null
            ? instances.Current
            : instances.VersionOf(actor.Name, OrgStepKernel.ResolveEntityKey(actor, env.Payload));
        if (version.VerifiedMaxMailboxes is { } bound && context.HopDepth > bound && context.Cascade.TryMarkBoundExceeded())
            events.RecordFlight(env.CorrelationId, env.Target, "CASCADE_BOUND_EXCEEDED",
                $"depth={context.HopDepth} exceeds verified MaxMailboxes={bound}");
    }

    private static Activity? StartActivity(string orgName, OrgEnvelope env, int depth, string targetKind)
    {
        var activity = OrgTelemetry.Source.StartActivity("org.delivery");
        activity?.SetTag("org.name", orgName);
        activity?.SetTag("org.correlation_id", env.CorrelationId);
        activity?.SetTag("org.envelope_id", env.EnvelopeId);
        activity?.SetTag("org.sender", env.Sender);
        activity?.SetTag("org.target", env.Target);
        activity?.SetTag("org.target.kind", targetKind);
        activity?.SetTag("org.msg_type", env.MsgType);
        activity?.SetTag("org.cascade.depth", depth);
        return activity;
    }
}

/// <summary>Connects one agent turn to the delivery that activated it.</summary>
/// <param name="rootEnvelopeId">The root of the agent's message, which its emits inherit.</param>
internal sealed class AgentTurnDelivery(
    EnvelopeRouter router, DeliveryContext context, string rootEnvelopeId, IDisposable? targetPermit = null) : IAgentTurnDelivery
{
    private readonly List<(OrgEnvelope Envelope, int HopCount)> _held = [];

    public bool RetriesFailedTurn => context.Internal;

    public void CheckRetryWindow() => context.CheckWindow?.Invoke();

    public bool Emit(OrgEnvelope envelope)
    {
        envelope = envelope with { RootEnvelopeId = rootEnvelopeId };
        if (router.FindAgentHop(envelope, context) is not { } hop) return false;
        if (!router.TrySchedule(envelope, hop)) _held.Add((envelope, hop));
        return true;
    }

    public async Task ReleaseTargetAndDeliverEmitsAsync(CancellationToken ct)
    {
        targetPermit?.Dispose();
        var below = context.ForAgentEmits();
        foreach (var (envelope, hop) in _held)
            await router.SendAsync(envelope, below with { HopCount = hop }, ct).ConfigureAwait(false);
    }
}
