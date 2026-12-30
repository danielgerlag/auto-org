using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Runs one actor turn: takes the instance's locks, loads its state, resolves the kernel's pre-commit effects, records the
/// turn and commits it. It returns the outbox batch the turn committed and never delivers it.
/// </summary>
internal sealed class ActorTurnRunner(
    ActorInstances instances,
    IActorStateStore store,
    PreCommitEffects effects,
    InternalDeliveryController flow,
    IngressAdmissionController admission,
    ReceiverWaitMeter waits,
    ActorTurnLog log,
    JsonlReplayRecorder? recorder,
    ShadowEvaluationRunner? shadow)
{
    /// <summary>Called with (correlation, actor, key, message type, outcome) after the kernel finished a turn, before it commits.</summary>
    public Action<string, string, string, string, string>? OnExecuted { get; set; }

    /// <summary>
    /// Runs a stateful turn. The locks are released before this returns, so the caller delivers the returned batch
    /// without holding the actor. Null when the turn has nothing to deliver.
    /// </summary>
    public async Task<CommittedBatch?> RunAsync(ActorDecl target, string key, OrgEnvelope env, DeliveryContext context, CancellationToken ct)
    {
        using var turnPass = await instances.EnterTurnAsync(ct).ConfigureAwait(false);
        var version = instances.VersionOf(target.Name, key);
        var actor = version.Actors.GetValueOrDefault(target.Name) ?? target;
        var reentrant = actor.IsReentrant || actor.Handlers.FirstOrDefault(h =>
            h.MsgType == env.MsgType && (h.AllowedSources.Contains(env.Sender) || h.AllowedSources.Contains("*")))?.IsReentrant == true;

        using var targetPermit = await flow.AcquireTargetPermitOrDeferAsync(
            actor.Name, context.DefersWhenBusy, context.Retry, ct).ConfigureAwait(false);
        await using var locks = new TurnLocks(store, flow, actor.Name, key);
        using (waits.Begin("actor"))
            await locks.AcquireAsync(context, context.IngressRoot ? admission : null, ct).ConfigureAwait(false);

        var committed = await instances.LoadCommittedAsync(actor, key, version.Spec.Version, ct).ConfigureAwait(false);
        using var activity = StartActivity(version, actor, key, env);
        var beforeTurn = shadow is not null ? committed.Clone() : null;
        log.Started(env, actor.Name);
        var clock = Stopwatch.StartNew();

        OrgStepKernel.TurnSession session;
        try { session = version.Kernel.BeginTurn(actor, key, committed, env); }
        catch (OrgAclDeniedException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw new OrgSecurityViolationException(ex.Message);
        }

        var results = new List<object?>();
        var step = session.Advance();
        while (step is NeedPreCommitEffect need)
        {
            // A reentrant turn gives up the actor while it waits outside, so other messages can interleave.
            if (reentrant) await locks.ReleaseAsync().ConfigureAwait(false);
            var result = await effects.ExecuteAsync(
                version, env.CorrelationId, actor.Name, actor.KeyBy is not null ? key : null, need.Effect, ct).ConfigureAwait(false);
            results.Add(result);
            if (reentrant)
            {
                await locks.ReacquireAsync(ct).ConfigureAwait(false);
                // Rebase onto what interleaved turns committed, so their field writes, processed ids and stashes survive.
                session.RebaseState(await instances.LoadCommittedAsync(actor, key, version.Spec.Version, ct).ConfigureAwait(false));
            }
            step = session.Resume(need.ContinuationId, result);
        }
        clock.Stop();

        recorder?.RecordActorTurn(env, results);
        if (beforeTurn is not null
            && shadow!.EvaluateTurn(version.Bundle.LawSha256, actor.Name, key, beforeTurn, env, results, step) is { Diverged: true } divergence)
            log.ShadowDiverged(env.CorrelationId, actor.Name, key, divergence);
        activity?.SetTag("org.outcome", step.GetType().Name);
        OnExecuted?.Invoke(env.CorrelationId, actor.Name, key, env.MsgType, step.GetType().Name);

        ActorDeliveryBatch? batch = null;
        switch (step)
        {
            case Stashed stashed:
                await locks.StoreTurn.CommitAsync(stashed.UpdatedState, ct: ct).ConfigureAwait(false);
                instances.Publish(actor.Name, key, stashed.UpdatedState);
                break;

            case Committed done:
                log.DecisionsEvaluated(env.CorrelationId, actor.Name, done);
                // The state and its outbox are stored together, before any effect of the turn leaves the process.
                if (done.Outbox.Count > 0 || done.UnstashedToReplay.Count > 0)
                    batch = Materialize(version, actor, key, env, done, context);
                await locks.StoreTurn.CommitAsync(done.NewState, batch, ct).ConfigureAwait(false);
                instances.Publish(actor.Name, key, done.NewState);
                break;
        }
        if (InboxOutcomeOf(step) is { } outcome) context.Handoff?.Report(env.EnvelopeId, outcome);
        log.Finished(env, actor.Name, key, step, clock.ElapsedMilliseconds);
        ThrowIfViolated(step);
        return batch is null ? null : (actor, key, batch);
    }

    /// <summary>
    /// Runs a stateless turn, then <paramref name="deliver"/> for its batch. The batch is stored nowhere, so the turn
    /// counts as done only once it is delivered, and a failed delivery fails the turn.
    /// </summary>
    public async Task RunStatelessAsync(
        ActorDecl actor, OrgEnvelope env, DeliveryContext context, Func<CommittedBatch, Task> deliver, CancellationToken ct)
    {
        const string key = OrgStepKernel.StatelessKey;
        var version = instances.Current;
        var clock = Stopwatch.StartNew();

        OrgStepKernel.TurnSession session;
        try { session = version.Kernel.BeginTurn(actor, key, ActorInstanceState.CreateInitial(actor), env); }
        catch (OrgAclDeniedException ex) { throw new OrgSecurityViolationException(ex.Message); }

        var step = session.Advance();
        while (step is NeedPreCommitEffect need)
            step = session.Resume(need.ContinuationId,
                await effects.ExecuteAsync(version, env.CorrelationId, actor.Name, null, need.Effect, ct).ConfigureAwait(false));
        clock.Stop();

        OnExecuted?.Invoke(env.CorrelationId, actor.Name, key, env.MsgType, step.GetType().Name);
        if (step is Committed done)
        {
            await deliver((actor, key, Materialize(version, actor, key, env, done, context))).ConfigureAwait(false);
            context.Handoff?.Report(env.EnvelopeId, InboxOutcome.StatelessCompleted);
        }
        else if (step is GuardBlocked)
            context.Handoff?.Report(env.EnvelopeId, InboxOutcome.GuardBlocked);
        log.FinishedStateless(env, actor.Name, step, clock.ElapsedMilliseconds);
        ThrowIfViolated(step);
    }

    private static ActorDeliveryBatch Materialize(
        BundleVersion version, ActorDecl actor, string key, OrgEnvelope env, Committed done, DeliveryContext context)
        => ActorStateCodec.Materialize(version.Spec.Name, actor, key, env, version.Bundle.LawSha256, actor.MemoryGroups,
            done.NewState, done.Outbox, done.UnstashedToReplay, hopCount: context.HopCount);

    private static string? InboxOutcomeOf(StepOutcome step) => step switch
    {
        DuplicateEnvelopeIgnored => InboxOutcome.DuplicateIgnored,
        GuardBlocked => InboxOutcome.GuardBlocked,
        Stashed => InboxOutcome.Stashed,
        Committed => InboxOutcome.Committed,
        _ => null
    };

    private static void ThrowIfViolated(StepOutcome step)
    {
        if (step is ContractViolation violation)
            throw new OrgSecurityViolationException($"{violation.Code}: {violation.Detail}");
    }

    private static Activity? StartActivity(BundleVersion version, ActorDecl actor, string key, OrgEnvelope env)
    {
        var activity = OrgTelemetry.Source.StartActivity("org.turn");
        activity?.SetTag("org.name", version.Spec.Name);
        activity?.SetTag("org.law_sha256", version.Bundle.LawSha256);
        activity?.SetTag("org.actor", actor.Name);
        activity?.SetTag("org.key", key);
        activity?.SetTag("org.correlation_id", env.CorrelationId);
        activity?.SetTag("org.envelope_id", env.EnvelopeId);
        activity?.SetTag("org.msg_type", env.MsgType);
        activity?.SetTag("org.sender", env.Sender);
        return activity;
    }

    /// <summary>
    /// The two locks one turn holds: this process's key lock, then the store's turn, which also fences other processes.
    /// Disposing releases whatever is held at that point.
    /// </summary>
    private sealed class TurnLocks(IActorStateStore store, InternalDeliveryController flow, string actorName, string key) : IAsyncDisposable
    {
        private readonly string _keyLock = $"{actorName}:{key}";
        private IDisposable? _keyPermit;
        private IActorTurn? _storeTurn;

        public IActorTurn StoreTurn => _storeTurn ?? throw new InvalidOperationException("Actor turn resumed without its lock.");

        /// <param name="admission">Set for the root of a public ingress request, which is shed when the key's queue is full.</param>
        public async Task AcquireAsync(DeliveryContext context, IngressAdmissionController? admission, CancellationToken ct)
        {
            using (admission?.EnterKeyWait(_keyLock, flow.GetKeyLock(_keyLock).IsBusy))
                _keyPermit = await flow.AcquireKeyLockAsync(_keyLock, context.DefersWhenBusy, context.Retry, ct).ConfigureAwait(false);
            _storeTurn = await store.OpenTurnAsync(actorName, key, ct).ConfigureAwait(false);
        }

        public async Task ReleaseAsync()
        {
            if (_storeTurn is not null) await _storeTurn.DisposeAsync().ConfigureAwait(false);
            _storeTurn = null;
            _keyPermit?.Dispose();
            _keyPermit = null;
        }

        /// <summary>Takes the locks back ahead of new messages. A turn that already ran effects is never deferred.</summary>
        public async Task ReacquireAsync(CancellationToken ct)
        {
            _keyPermit = await flow.GetKeyLock(_keyLock).AcquireUnboundedAsync(isRetry: true, ct).ConfigureAwait(false);
            _storeTurn = await store.OpenTurnAsync(actorName, key, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_storeTurn is not null)
            {
                try { await _storeTurn.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            _keyPermit?.Dispose();
        }
    }
}
