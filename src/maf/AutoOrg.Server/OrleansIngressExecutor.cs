using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using Microsoft.Extensions.Logging;
using Orleans;

namespace AutoOrg.Server;

/// <summary>
/// Delivers an Orleans lane head: actor targets through <see cref="OrleansOrgRouter"/> (stateful actor grains return at
/// receiver commit and flush their outbox asynchronously on their own turn, so <c>outputsComplete</c> is <c>false</c>),
/// agent targets in this silo's engine, as the synchronous Orleans ingress does. Preflight re-runs against the bundle
/// first, so a target the bundle no longer allows fails without a retry.
/// </summary>
public sealed class OrleansIngressExecutor(
    IGrainFactory grains,
    OrgFabricEngine engine,
    string podId,
    OrleansInboxSettings? settings = null,
    IOrleansEffectHost? effectHost = null,
    ILogger<OrleansIngressExecutor>? logger = null) : IIngressLaneExecutor
{
    public async Task<IngressExecution> ExecuteAsync(InboxEntry entry, CancellationToken ct)
    {
        var env = entry.Envelope;
        var spec = engine.ActiveBundle.Spec;
        if (!ExternalIngressGuard.ValidateTarget(spec, env.Target, out var targetErr))
            return IngressExecution.Fail(InboxOutcome.TargetRemoved, targetErr);
        if (!ExternalIngressGuard.Validate(spec, env.Sender, env.MsgType, out var aclErr)
            || !ExternalIngressGuard.ValidateRoute(spec, env.Target, env.Sender, env.MsgType, out aclErr))
            return IngressExecution.Fail(InboxOutcome.AclDenied, aclErr);

        try
        {
            // Stateful actor grains return after WriteStateAsync and flush PendingOutbox asynchronously on their
            // own turn, so any cascade that can reach a stateful actor may still have pending descendant outputs.
            var outputsComplete = !CanReachStatefulActor(spec, env.Target);
            if (spec.Actors.FirstOrDefault(a => a.Name == env.Target) is { } actor)
            {
                var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
                var dto = new OrleansEnvelopeDto
                {
                    EnvelopeId = env.EnvelopeId,
                    CorrelationId = env.CorrelationId,
                    Sender = env.Sender,
                    Target = env.Target,
                    MsgType = env.MsgType,
                    PayloadJson = env.Payload.ToDictionary(k => k.Key, k => JsonSerializer.Serialize(k.Value), StringComparer.Ordinal),
                    InboxRootEnvelopeId = env.RootEnvelopeId ?? env.EnvelopeId
                };
                var releaseAtCommit = settings?.Options.ReleaseAtHandoff ?? true;
                if (!actor.IsStateless && releaseAtCommit)
                {
                    var commit = await OrleansOrgRouter.CommitAsync(grains, actor, key, dto).ConfigureAwait(false);
                    if (commit.HasPendingWork)
                    {
                        var replay = commit.UnstashedToReplay;
                        var outbox = commit.CommittedOutbox;
                        return IngressExecution.HandedOff(
                            MapOutcome(commit.Outcome, actor), podId,
                            async flushCt =>
                            {
                                // Dispatch external outbox effects off-grain so slow flushes never block subsequent
                                // same-key commits on a non-reentrant OrgActorGrain.
                                var canDispatchOffGrain = effectHost is not null
                                    && outbox.Count > 0
                                    && outbox.All(i => i.ItemId != Guid.Empty && i.Kind is not ("schedule_reminder" or "cancel_reminder"));
                                if (canDispatchOffGrain)
                                {
                                    var grain = OrleansOrgRouter.GetStatefulActor(grains, actor, key);
                                    foreach (var item in outbox)
                                    {
                                        var corr = string.IsNullOrEmpty(item.CorrelationId) ? key : item.CorrelationId;
                                        try
                                        {
                                            await effectHost!.DispatchOutboxItemAsync(corr, actor.Name, key, item, flushCt).ConfigureAwait(false);
                                        }
                                        catch (UnknownEmitTargetException ex)
                                        {
                                            await grain.RecordOutboxDispatchFailureAsync(item.ItemId, ex.Message, permanent: true).ConfigureAwait(false);
                                            continue;
                                        }
                                        catch (Exception ex) when (ex is not OperationCanceledException || !flushCt.IsCancellationRequested)
                                        {
                                            await grain.RecordOutboxDispatchFailureAsync(item.ItemId, ex.Message, permanent: false).ConfigureAwait(false);
                                            throw;
                                        }
                                        await grain.AcknowledgeOutboxItemAsync(item.ItemId).ConfigureAwait(false);
                                    }
                                    if (replay.Count > 0)
                                        await OrleansOrgRouter.FlushAndReplayAsync(grains, actor, key, replay).ConfigureAwait(false);
                                }
                                else
                                {
                                    await OrleansOrgRouter.FlushAndReplayAsync(grains, actor, key, replay).ConfigureAwait(false);
                                }
                            });
                    }
                    return IngressExecution.Completed(MapOutcome(commit.Outcome, actor), podId);
                }
                var outcome = await OrleansOrgRouter.DeliverAsync(grains, actor, key, dto).ConfigureAwait(false);
                return IngressExecution.Completed(MapOutcome(outcome, actor), podId, outputsComplete: outputsComplete);
            }
            // The handoff reports the receiver's outcome: an agent whose budget refused the root fails it (422), like the
            // inbox dispatcher does, instead of completing it.
            var handoff = await engine.SubmitExternalWithHandoffAsync(
                env with { Payload = new Dictionary<string, object?>(env.Payload, StringComparer.Ordinal) }, ct).ConfigureAwait(false);
            if (handoff.Outcome == InboxOutcome.BudgetExceeded)
                return IngressExecution.Fail(InboxOutcome.BudgetExceeded, IngressDispatcher.BudgetExceededError(env));
            if (handoff.Pending.Count > 0) await engine.DeliverPendingAsync(handoff, ct).ConfigureAwait(false);
            return IngressExecution.Completed(handoff.Outcome == InboxOutcome.Committed ? InboxOutcome.AgentCompleted : handoff.Outcome, podId, outputsComplete: outputsComplete);
        }
        catch (OrgSecurityViolationException ex)
        {
            return IngressExecution.Fail(IngressDispatcher.ClassifyViolation(ex.Message), ex.Message);
        }
        catch (OrgAclDeniedException ex)
        {
            return IngressExecution.Fail(InboxOutcome.AclDenied, ex.Message);
        }
        catch (Exception ex) when (ex is OrgConfigurationException or NotSupportedException)
        {
            logger?.LogError(ex, "Permanent configuration error delivering Orleans ingress envelope {EnvelopeId} (correlationId={CorrelationId}, target={Target}, msgType={MsgType})",
                env.EnvelopeId, env.CorrelationId, env.Target, env.MsgType);
            return IngressExecution.Fail(InboxOutcome.InternalError, ex.Message);
        }
    }

    /// <summary>Grain step names to the shared outcome vocabulary.</summary>
    public static string MapOutcome(string grainOutcome, ActorDecl actor) => grainOutcome switch
    {
        "Committed" => actor.IsStateless ? InboxOutcome.StatelessCompleted : InboxOutcome.Committed,
        "DuplicateIgnored" => InboxOutcome.DuplicateIgnored,
        "GuardBlocked" or "ApprovalGateExpired" => InboxOutcome.GuardBlocked,
        "Stashed" => InboxOutcome.Stashed,
        _ => InboxOutcome.Committed
    };

    /// <summary>True when <paramref name="rootTarget"/> is a stateful actor or can emit (directly or transitively) to one.</summary>
    public static bool CanReachStatefulActor(OrgSpec spec, string rootTarget)
    {
        var actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var agents = spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(rootTarget);

        static void EnqueueEmits(IEnumerable<ActorStmt> stmts, Queue<string> q)
        {
            foreach (var stmt in stmts)
            {
                switch (stmt)
                {
                    case EmitStmt em:
                        foreach (var t in em.Targets) q.Enqueue(t);
                        break;
                    case IfStmt branch:
                        EnqueueEmits(branch.ThenBranch, q);
                        EnqueueEmits(branch.ElseBranch, q);
                        break;
                }
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current)) continue;
            if (actors.TryGetValue(current, out var actor))
            {
                if (!actor.IsStateless) return true;
                foreach (var handler in actor.Handlers)
                    EnqueueEmits(handler.Body, queue);
            }
            else if (agents.TryGetValue(current, out var agent))
            {
                foreach (var route in agent.Emits)
                    foreach (var t in route.Targets)
                        queue.Enqueue(t);
            }
        }
        return false;
    }
}
