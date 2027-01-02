using System.ClientModel;
using System.Globalization;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Delivers committed outbox batches at least once: takes the batch's lease, dispatches its effects and replays from the
/// stored cursor, then acknowledges, defers, retries or dead-letters it. It also drains the batches a cascade leaves behind.
/// </summary>
internal sealed class BatchDelivery(
    ActorInstances instances,
    OutboxDeliveryLeases leases,
    OutboxDispatcher dispatcher,
    InternalDeliveryController flow,
    EnclosingDelivery enclosing,
    OrgEventLog events,
    Func<OutboxRetryPolicy> retryPolicy,
    TimeProvider clock,
    Func<DeliveryContext, LocalOutboxHost> hostFor)
{
    private readonly record struct StoredDelivery(bool Delivered, Task? WaitForHead);
    private readonly record struct LeaseEnd(ActorDeliveryBatch Batch, bool Deferred, Task? WaitForHead);

    /// <summary>
    /// Runs <paramref name="entry"/>, then delivers the batches it left in the backlog, and theirs, until none is left. An
    /// error stops it: the remaining batches are stored, so recovery delivers them.
    /// </summary>
    public async Task RunCascadeAsync(DeliveryContext context, Func<Task> entry, CancellationToken ct)
    {
        var ownsCascade = !enclosing.Exists;
        try
        {
            await entry().ConfigureAwait(false);
            while (context.Backlog.TryDequeue(out var next))
                await DeliverAsync(next.Batch, context with { HopDepth = next.HopDepth }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (ownsCascade && context.Cascade.Max > 0)
                OrgTelemetry.CascadeDepth.Record(context.Cascade.Max,
                    new KeyValuePair<string, object?>("org.name", instances.Current.Spec.Name));
        }
    }

    /// <summary>
    /// Delivers one batch and adds the batches it causes to the backlog. Returns false when the batch isn't finished: it was
    /// deferred, or another deliverer holds or took its lease.
    /// </summary>
    public async Task<bool> DeliverAsync(CommittedBatch committed, DeliveryContext context, CancellationToken ct)
    {
        if (committed.Actor.IsStateless)
        {
            await DeliverUnstoredAsync(committed, context, ct).ConfigureAwait(false);
            return true;
        }
        if (context.InInternalPool)
            return (await DeliverStoredAsync(committed, context, isRetry: false, ct).ConfigureAwait(false)).Delivered;

        // An inbox cascade that awaits forwarded work also awaits a preceding external send owned here.
        while (true)
        {
            StoredDelivery result = default;
            await flow.RunInInternalPoolAsync(async () => result = await DeliverStoredAsync(
                committed, context with { InInternalPool = true }, isRetry: false, ct,
                awaitHead: context.AwaitForwardedCascade).ConfigureAwait(false), ct).ConfigureAwait(false);
            if (result.Delivered) return true;
            if (result.WaitForHead is not { } head) return false;
            // The preceding output owns this process's lease; wait outside the pool so it can finish and release it.
            try { await head.WaitAsync(leases.WaitTimeout, clock, ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                context.Tally?.RecordLeftBatch();
                ScheduleRetry(committed, context.InboxRoot);
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ScheduleRetry(committed, context.InboxRoot);
                throw;
            }
        }
    }

    /// <summary>
    /// Delivers a stateless turn's batch. There is no stored cursor to resume from, so nothing below may defer: that would
    /// rerun the effects that already happened.
    /// </summary>
    private async Task DeliverUnstoredAsync(CommittedBatch committed, DeliveryContext context, CancellationToken ct)
    {
        var (actor, key, batch) = committed;
        var below = context.ForBatch() with { Internal = false, Retry = false };
        enclosing.Enter(below);
        // The receiver may have waited for its turn, or for a role, since the stored batch was checked.
        void CheckWindow(int next)
        {
            // A tool can ignore the token and return after the stored batch's lease was lost. Its new holder runs this turn again.
            if (below.InStoredBatch) ct.ThrowIfCancellationRequested();
            if (MayRepeatToolCall(batch with { DeliveredThrough = next })) below.CheckWindow?.Invoke();
        }
        CheckWindow(0);
        await dispatcher.DispatchAsync(actor, key, batch, hostFor(below), onDelivered: CheckWindow, ct: ct).ConfigureAwait(false);
        await ReplayAsync(batch, below, start: 0, onDelivered: null, ct).ConfigureAwait(false);
        AddToBacklog(context, below);
    }

    private async Task<StoredDelivery> DeliverStoredAsync(
        CommittedBatch committed, DeliveryContext context, bool isRetry, CancellationToken ct, bool awaitHead = false)
    {
        var below = context.ForBatch() with { Internal = true, Retry = isRetry, InStoredBatch = true };
        enclosing.Enter(below);
        if (await DeliverUnderLeaseAsync(committed, below, ct).ConfigureAwait(false) is not { } end)
        {
            context.Tally?.RecordLeftBatch();
            return new(false, null);
        }
        // The lease is released by now. A deferred batch still passes on what its delivered effects committed.
        if (end.Deferred)
        {
            if (awaitHead && end.WaitForHead is not null)
            {
                AddToBacklog(context, below);
                return new(false, end.WaitForHead);
            }
            context.Tally?.RecordLeftBatch();
            ScheduleRetry((committed.Actor, committed.Key, end.Batch), context.InboxRoot);
        }
        AddToBacklog(context, below);
        return new(!end.Deferred, null);
    }

    /// <summary>Returns null when another deliverer has the batch, whether from the start or by taking the lease over.</summary>
    private async Task<LeaseEnd?> DeliverUnderLeaseAsync(
        CommittedBatch committed, DeliveryContext context, CancellationToken ct)
    {
        var (actor, key, _) = committed;
        await using var lease = await leases.TryAcquireAsync(actor, key, committed.Batch, ct).ConfigureAwait(false);
        if (lease is null) return null;

        var batch = lease.Batch;
        var cursor = batch.DeliveredThrough;
        var earlierOutput = lease.EarlierExternalOutput;
        // Runs before each effect up to the one that failed: repeating the earlier ones can outlast the window.
        DateTimeOffset? FailingSince() => cursor <= Math.Max(batch.DeliveredThrough, batch.FailedEffect) ? batch.FirstFailedAtUtc : null;
        void AdvanceTo(int next)
        {
            cursor = next;
            // A tool can ignore the token, so check here that the remaining effects still belong to this deliverer.
            lease.Token.ThrowIfCancellationRequested();
            if (retryPolicy().IsWindowOver(FailingSince(), clock.GetUtcNow())
                && MayRepeatToolCall(batch with { DeliveredThrough = cursor }))
                throw new OutboxRetryWindowException(batch.FirstFailedAtUtc!.Value, batch.LastError);
        }
        context = context with { CheckWindow = () => AdvanceTo(cursor), FailingSince = FailingSince };
        try
        {
            // Never wait for another batch while holding a lease, turn lock or pool slot. The retry checks the head again.
            if (lease.DeferredReason is { } reason) throw new DeliveryDeferredException(reason);
            AdvanceTo(cursor);
            // Losing the lease cancels its token: the new holder owns the remaining effects and the acknowledgement.
            async Task<bool> BeforeEffect(int index)
            {
                if (batch.Effects[index].Effect is not EmitMessageOutbox { Target: "External" }) return true;
                if (index > batch.DeliveredThrough && !await lease.TryCheckpointAsync(index).ConfigureAwait(false)) return false;
                // Re-read the head under the still-held batch lease immediately before sending. A preceding live turn
                // keeps its output place even while a tool retries; its acknowledgement is the only way to pass it.
                var head = await lease.LoadExternalHeadAsync(actor).ConfigureAwait(false);
                if (head is null) return false;
                if (head.BatchId == batch.BatchId) return true;
                earlierOutput = lease.LocalHead(head.BatchId);
                throw new DeliveryDeferredException("earlier_external_output_batch");
            }
            if (!await dispatcher.DispatchCoreAsync(actor, key, batch, hostFor(context), cursor, AdvanceTo, lease.Token, BeforeEffect).ConfigureAwait(false))
                return null;
            await ReplayAsync(batch, context, cursor - batch.Effects.Count, AdvanceTo, lease.Token).ConfigureAwait(false);
            if (!await lease.TryAcknowledgeAsync().ConfigureAwait(false)) return null;
            flow.MarkAcknowledged(RetryKey(actor, key, batch));
            return new(batch, false, null);
        }
        catch (DeliveryDeferredException ex) when (!ct.IsCancellationRequested)
        {
            if (cursor > batch.DeliveredThrough && !await lease.TryCheckpointAsync(cursor).ConfigureAwait(false)) return null;
            flow.RecordDeferred(ex.Reason);
            events.RecordFlight(batch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_DEFERRED",
                $"batch={batch.BatchId} delivered_through={cursor} reason={ex.Reason}");
            return new(batch with { DeliveredThrough = cursor }, true, earlierOutput);
        }
        catch (OperationCanceledException) when (lease.Lost && !ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Stored progress starts a new count for the effect that failed now. If it can't be stored, the old count goes on.
            var counted = batch;
            if (cursor > batch.DeliveredThrough)
            {
                try { if (await lease.TryCheckpointAsync(cursor).ConfigureAwait(false)) counted = batch.Advanced(cursor); } catch { }
            }
            var failedEffect = cursor < batch.Effects.Count ? batch.Effects[cursor].Effect : null;
            var kind = KindOf(ex, failedEffect);
            var notSent = ex is OutboxRetryWindowException || (failedEffect is InvokeIrreversibleToolOutbox && DeliveryFailures.WasNotSent(ex));
            var (limited, now) = (kind == DeliveryFailureKind.Limited, clock.GetUtcNow());
            var next = retryPolicy().NextAttempt(kind,
                counted.Attempts + 1, counted.LimitedAttempts + (limited ? 1 : 0), counted.FirstFailedAtUtc, now);
            if (await lease.RecordFailureAsync(new BatchFailure(ex.Message, now, next, limited, cursor, notSent)).ConfigureAwait(false) is { } failed)
                // Nothing was tried after the window, so the effect that failed is the stored one.
                RecordFailure(actor, key, failed, ex is OutboxRetryWindowException ? failed.CurrentEffect : failedEffect, ex.GetType().Name, ModelFailure.Summarize(ex), kind == DeliveryFailureKind.Permanent);
            throw;
        }
    }

    /// <summary>Sends the messages this turn unstashed, from index <paramref name="start"/>. They follow the batch's effects.</summary>
    private async Task ReplayAsync(
        ActorDeliveryBatch batch, DeliveryContext context, int start, Action<int>? onDelivered, CancellationToken ct)
    {
        var host = hostFor(context with { HopCount = batch.HopCount });
        for (var index = Math.Max(0, start); index < batch.ReplayEnvelopes.Count; index++)
        {
            await host.ReplayAsync(batch.ReplayEnvelopes[index], ct).ConfigureAwait(false);
            onDelivered?.Invoke(batch.Effects.Count + index + 1);
        }
    }

    private static void AddToBacklog(DeliveryContext context, DeliveryContext below)
    {
        foreach (var child in below.Committed!) context.Backlog.Enqueue((child, context.HopDepth + 1));
    }

    /// <summary>The retry starts a new cascade on its own flow, so only the inbox root carries over.</summary>
    private void ScheduleRetry(CommittedBatch committed, string? inboxRoot)
        => flow.ScheduleDeferredRetry(RetryKey(committed.Actor, committed.Key, committed.Batch), ct =>
        {
            var context = enclosing.Begin() with { InboxRoot = inboxRoot };
            return RunCascadeAsync(context, () => DeliverStoredAsync(committed, context, isRetry: true, ct), ct);
        });

    /// <summary>Only a batch's own memory effect stays denied. A receiver that was denied runs again under the active bundle.</summary>
    internal static DeliveryFailureKind KindOf(Exception ex, OutboxEffect? failedEffect)
    {
        if (ex is UnknownEmitTargetException or ToolBudgetExceededException
            || (ex is MemoryAccessDeniedException && failedEffect is AppendMemoryOutbox or CurateMemoryOutbox))
            return DeliveryFailureKind.Permanent;
        var kind = DeliveryFailures.KindOf(ex);
        return kind == DeliveryFailureKind.Limited && !DeliveryFailures.IsAgentTurn(ex) && IsTransientProviderError(ex)
            ? DeliveryFailureKind.Temporary : kind;
    }

    /// <summary>A judge's provider, whose errors the shared rules don't know.</summary>
    private static bool IsTransientProviderError(Exception? ex)
        => ex is not null && (ex is ITransientModelError { IsTransient: true }
            || (ex is ClientResultException result && ModelFailure.IsTransientStatus(result.Status))
            || IsTransientProviderError(ex.InnerException));

    /// <summary>
    /// Whether delivering the rest of the batch can repeat an irreversible call. A stateless actor or an agent keeps nothing that
    /// shows whether its tools were called. A stateful actor commits its own batch. This looks at every effect that isn't stored
    /// as delivered: when a checkpoint fails, the call that was tried can be behind the stored cursor.
    /// </summary>
    public bool MayRepeatToolCall(ActorDeliveryBatch batch) => batch.Effects.Skip(batch.DeliveredThrough).Any(e => e.Effect switch
    {
        InvokeIrreversibleToolOutbox => true,
        EmitMessageOutbox emit => instances.Current.Agents.ContainsKey(emit.Target)
            || (instances.Current.Actors.TryGetValue(emit.Target, out var receiver) && receiver.IsStateless),
        _ => false
    });

    /// <summary>Records that an operator stopped a batch, which is dead now.</summary>
    public void RecordStopped(ActorDecl actor, string key, ActorDeliveryBatch stopped)
        => RecordFailure(actor, key, stopped, stopped.CurrentEffect, "StoppedByOperator", stopped.LastError!, permanent: false);

    private void RecordFailure(ActorDecl actor, string key, ActorDeliveryBatch batch, OutboxEffect? failedEffect, string errorType, string error, bool permanent)
    {
        var principal = $"{actor.Name}[{key}]";
        if (!batch.Dead)
        {
            events.RecordFlight(batch.CorrelationId, principal, "OUTBOX_BATCH_RETRY_FAILED",
                $"batch={batch.BatchId} attempts={batch.Attempts} next={Time(batch.NextAttemptAtUtc)} error={batch.LastError}");
            if (OutboxRetryPolicy.WarnsAfter(batch.Attempts))
            {
                if (!OutboxRetryPolicy.IsLate(batch.Attempts - 1))
                    OrgTelemetry.DeliveryBatchLate.Add(1,
                        new KeyValuePair<string, object?>("org.name", instances.Current.Spec.Name),
                        new KeyValuePair<string, object?>("org.actor", actor.Name));
                var status = $"failing since {Time(batch.FirstFailedAtUtc)}, attempts={batch.Attempts}, next={Time(batch.NextAttemptAtUtc)}, gives up by {Time(batch.FirstFailedAtUtc + retryPolicy().Window)}";
                events.RecordFlight(batch.CorrelationId, principal, "OUTBOX_BATCH_RETRYING", $"batch={batch.BatchId} {status} error={batch.LastError}");
                events.WriteError($"[autoorg.outbox] batch '{batch.BatchId}' for {principal} is not delivered yet: {status}: {error}");
            }
            return;
        }
        events.RecordFlight(batch.CorrelationId, principal, "OUTBOX_BATCH_DEAD",
            $"batch={batch.BatchId} attempts={batch.Attempts} error={batch.LastError}");
        OrgTelemetry.DeliveryBatchDeadLettered.Add(1,
            new KeyValuePair<string, object?>("org.name", instances.Current.Spec.Name),
            new KeyValuePair<string, object?>("org.actor", actor.Name),
            new KeyValuePair<string, object?>("org.permanent", permanent));
        events.WriteError($"[autoorg.outbox] batch '{batch.BatchId}' for {principal} dead-lettered after {batch.Attempts} attempts: {error}");
        // The agent's turn threw this failure instead of escalating it, so that the batch could retry. Now nothing will.
        if (failedEffect is EmitMessageOutbox emit && instances.Current.Agents.TryGetValue(emit.Target, out var binding))
            events.RecordHarnessEscalation(batch.CorrelationId, binding.Agent, "AGENT_ERROR_ESCALATE", $"ModelError:{errorType}");
    }

    private static string Time(DateTimeOffset? time) => time?.ToUniversalTime().ToString(
        time.Value.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-ddTHH:mm:ssZ" : "yyyy-MM-ddTHH:mm:ss.ffffffZ",
        CultureInfo.InvariantCulture) ?? "never";

    private static string RetryKey(ActorDecl actor, string key, ActorDeliveryBatch batch) => $"{actor.Name}\n{key}\n{batch.BatchId}";
}

/// <summary>Connects the shared dispatcher to this engine for one batch: envelopes go through the router with the batch's context.</summary>
internal sealed class LocalOutboxHost(EnvelopeRouter router, IRoleTaskHandler roleTasks, DeliveryContext context) : IOutboxHost
{
    public Task SendEmitAsync(OrgEnvelope envelope, int hopCount, CancellationToken ct)
        => router.SendAsync(envelope, context with { HopCount = hopCount }, ct);

    public Task ReplayAsync(OrgEnvelope envelope, CancellationToken ct) => router.SendAsync(envelope, context, ct);

    public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct)
        => roleTasks.AssignRoleTaskAsync(request.RootEnvelopeId is null ? request with { RootEnvelopeId = context.InboxRoot } : request, ct);

    /// <summary>A role's answer comes from outside the organization, so it starts a new count of hops, as a parked answer does.</summary>
    public Task SendRoleResponseAsync(OrgEnvelope response, CancellationToken ct)
        => router.SendAsync(response, context with { HopCount = 0, CheckWindow = null, FailingSince = null }, ct);

    /// <summary>A new count of hops too. The timeout turn's batch is delivered right away, before the effects that follow the role task.</summary>
    public Task SendRoleTimeoutAsync(OrgEnvelope timeout, CancellationToken ct)
        => router.RouteAsync(timeout, context with { Committed = null, HopCount = 0, CheckWindow = null, FailingSince = null }, ct);
}
