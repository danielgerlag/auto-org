using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>The parts of outbox dispatch that differ between hosts: where envelopes go and who answers role tasks.</summary>
public interface IOutboxHost
{
    /// <summary>Sends an actor's emit to its receiver. <paramref name="hopCount"/> is the emit's own hop, for <c>[delivery] max_hops</c>.</summary>
    Task SendEmitAsync(OrgEnvelope envelope, int hopCount, CancellationToken ct);

    Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct);

    /// <summary>Returns a role's answer to the actor. Needed only when <see cref="AssignRoleTaskAsync"/> can answer instead of parking.</summary>
    Task SendRoleResponseAsync(OrgEnvelope response, CancellationToken ct)
        => throw new NotSupportedException("This host parks every role task, so none is answered during dispatch.");

    /// <summary>Tells the actor that its role task expired. Needed only when <see cref="AssignRoleTaskAsync"/> can time out.</summary>
    Task SendRoleTimeoutAsync(OrgEnvelope timeout, CancellationToken ct)
        => throw new NotSupportedException("This host parks every role task, so none expires during dispatch.");
}

/// <summary>
/// Dispatches one outbox batch's effects in order, with the engine's tools, memory, budgets and records. The MAF engine and
/// external actor hosts (such as the Microsoft Orleans appliance) share it, so a committed effect does and records the same
/// on both. It doesn't store anything: the caller owns the batch's lease, cursor and retries.
/// </summary>
public sealed class OutboxDispatcher
{
    private readonly ActorInstances _instances;
    private readonly IReadOnlyDictionary<string, IOrgToolAdapter> _tools;
    private readonly ScopedMemoryBroker _memory;
    private readonly BudgetGate _budget;
    private readonly ActorTimerScheduler _timers;
    private readonly IReminderStore _reminders;
    private readonly Action _wakeReminders;
    private readonly InternalDeliveryController _flow;
    private readonly OrgEventLog _events;

    internal OutboxDispatcher(
        ActorInstances instances,
        IReadOnlyDictionary<string, IOrgToolAdapter> tools,
        ScopedMemoryBroker memory,
        BudgetGate budget,
        ActorTimerScheduler timers,
        IReminderStore reminders,
        Action wakeReminders,
        InternalDeliveryController flow,
        OrgEventLog events)
    {
        _instances = instances;
        _tools = tools;
        _memory = memory;
        _budget = budget;
        _timers = timers;
        _reminders = reminders;
        _wakeReminders = wakeReminders;
        _flow = flow;
        _events = events;
    }

    /// <summary>
    /// Dispatches the batch's effects from index <paramref name="start"/>. <paramref name="onDelivered"/> receives the index
    /// after each finished effect, so the caller knows where to resume when a later effect throws.
    /// </summary>
    public Task DispatchAsync(
        ActorDecl actor, string key, ActorDeliveryBatch batch, IOutboxHost host,
        int start = 0, Action<int>? onDelivered = null, CancellationToken ct = default)
        => DispatchCoreAsync(actor, key, batch, host, start, onDelivered, ct);

    /// <summary>Stops before an effect when its caller no longer owns the batch. Returns false in that case.</summary>
    internal async Task<bool> DispatchCoreAsync(
        ActorDecl actor, string key, ActorDeliveryBatch batch, IOutboxHost host,
        int start, Action<int>? onDelivered, CancellationToken ct, Func<int, Task<bool>>? beforeEffect = null)
    {
        for (var index = Math.Max(0, start); index < batch.Effects.Count; index++)
        {
            var delivery = batch.Effects[index];
            var started = Stopwatch.GetTimestamp();
            try
            {
                if (beforeEffect is not null && !await beforeEffect(index).ConfigureAwait(false)) return false;
                await DispatchEffectAsync(actor, key, batch, delivery, host, ct).ConfigureAwait(false);
                onDelivered?.Invoke(index + 1);
            }
            finally
            {
                OrgTelemetry.DeliveryEffectLatency.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,
                    new KeyValuePair<string, object?>("org.name", _instances.Current.Spec.Name),
                    new KeyValuePair<string, object?>("effect.kind", KindName(delivery.Effect)));
            }
        }
        return true;
    }

    private async Task DispatchEffectAsync(
        ActorDecl actor, string key, ActorDeliveryBatch batch, ActorDeliveryEffect delivery, IOutboxHost host, CancellationToken ct)
    {
        var corrId = batch.CorrelationId;
        var principal = $"{actor.Name}[{key}]";
        switch (delivery.Effect)
        {
            case InvokeIrreversibleToolOutbox call:
                await InvokeToolAsync(corrId, actor, key, call, batch.LawSha256, ct).ConfigureAwait(false);
                break;

            case AppendMemoryOutbox append:
                AppendMemory(corrId, actor.Name, batch.MemoryGroups, append);
                break;

            case CurateMemoryOutbox curate:
                CurateMemory(corrId, actor.Name, batch.MemoryGroups, curate);
                break;

            case ScheduleTimerOutbox timer:
                _timers.Schedule(actor.Name, key, timer.TimerName, corrId,
                    DurationParser.Parse(timer.AfterDuration), ParseOptional(timer.EveryDuration));
                _events.RecordFlight(corrId, principal, "TIMER_SCHEDULED",
                    $"{timer.TimerName} after {timer.AfterDuration}{Every(timer.EveryDuration)}");
                break;

            case CancelTimerOutbox timer:
                _timers.Cancel(actor.Name, key, timer.TimerName);
                _events.RecordFlight(corrId, principal, "TIMER_CANCELLED", timer.TimerName);
                break;

            case ScheduleReminderOutbox reminder:
                await _reminders.ScheduleAsync(actor.Name, key, reminder.ReminderName, corrId,
                    DurationParser.Parse(reminder.AfterDuration), ParseOptional(reminder.EveryDuration), ct).ConfigureAwait(false);
                _wakeReminders();
                _events.RecordFlight(corrId, principal, "REMINDER_SCHEDULED",
                    $"{reminder.ReminderName} after {reminder.AfterDuration}{Every(reminder.EveryDuration)}");
                break;

            case CancelReminderOutbox reminder:
                await _reminders.CancelAsync(actor.Name, key, reminder.ReminderName, ct).ConfigureAwait(false);
                _events.RecordFlight(corrId, principal, "REMINDER_CANCELLED", reminder.ReminderName);
                break;

            case EmitMessageOutbox emit:
                var hop = batch.HopCount + 1;
                if (_flow.IsHopLimitExceeded(hop))
                {
                    _events.RecordHopLimitExceeded(corrId, principal, emit.MsgType, emit.Target, hop, _flow.Binding.MaxHops);
                    break;
                }
                _events.EmitPacket(corrId, actor.Name, emit.Target, emit.MsgType);
                await host.SendEmitAsync(delivery.Envelope!, hop, ct).ConfigureAwait(false);
                break;

            case RoleTaskOutbox task:
                await AssignRoleTaskAsync(actor, key, batch, delivery, task, host, ct).ConfigureAwait(false);
                break;

            case EscalateOutbox escalation:
                Escalate(corrId, actor.Name, key, escalation);
                break;
        }
    }

    /// <summary>Notices when the call goes out, because it can fail before that.</summary>
    private sealed class SentCall(IOrgToolAdapter tool) : IOrgToolAdapter
    {
        public bool Sent { get; private set; }
        public string ToolName => tool.ToolName;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Sent = true;
            return tool.InvokeAsync(opName, ctx, args, ct);
        }
    }

    private async Task InvokeToolAsync(
        string corrId, ActorDecl actor, string key, InvokeIrreversibleToolOutbox call, string lawSha256, CancellationToken ct)
    {
        SentCall? sending = null;
        try { await InvokeToolAsync(corrId, actor, key, call, lawSha256, tool => sending = new(tool), ct).ConfigureAwait(false); }
        catch (Exception ex) when (sending is not { Sent: true })
        {
            DeliveryFailures.MarkNotSent(ex);
            throw;
        }
    }

    private async Task InvokeToolAsync(
        string corrId, ActorDecl actor, string key, InvokeIrreversibleToolOutbox call, string lawSha256,
        Func<IOrgToolAdapter, IOrgToolAdapter> watch, CancellationToken ct)
    {
        var spec = _instances.Current.Spec;
        using var activity = OrgTelemetry.Source.StartActivity("org.outbox");
        activity?.SetTag("org.name", spec.Name);
        activity?.SetTag("org.law_sha256", lawSha256);
        activity?.SetTag("org.correlation_id", corrId);
        activity?.SetTag("org.actor", actor.Name);
        activity?.SetTag("org.outbox.kind", "irreversible_tool");
        activity?.SetTag("org.tool", $"{call.ToolName}.{call.OpName}");
        activity?.SetTag("org.idempotency_key", call.IdempotencyKey);
        if (!_tools.TryGetValue(call.ToolName, out var tool))
            throw new OrgConfigurationException($"Missing Plane 3 tool adapter for '{call.ToolName}'.");
        _events.EmitPacket(corrId, actor.Name, call.ToolName, $"{call.OpName} [outbox]", "tool");
        _events.EmitNodeStatus(corrId, call.ToolName, "active", $"{call.OpName} (idempotent)");
        var clock = Stopwatch.StartNew();
        var context = new OrgCallContext(
            corrId, actor.Name, IdempotencyKey: call.IdempotencyKey, CallerKey: actor.KeyBy is not null ? key : null);
        var (result, costUsd) = await _budget.InvokeToolAsync(watch(tool), call.OpName, context,
            OrgValueTypes.CoerceToolArgs(spec, call.ToolName, call.OpName, call.NamedArgs), ct).ConfigureAwait(false);
        var spent = _budget.Tracker.GetSnapshot(corrId);
        activity?.SetTag("org.budget.usd", spent.TotalUsd);
        activity?.SetTag("org.budget.breached", spent.Breached);
        clock.Stop();
        _events.EmitPacket(corrId, call.ToolName, actor.Name, "OK", "tool");
        _events.EmitNodeStatus(corrId, call.ToolName, "success", $"{call.OpName} ({clock.ElapsedMilliseconds}ms)");
        _events.RecordFlight(corrId, $"Tool:{call.ToolName}.{call.OpName}", "OUTBOX_IRREVERSIBLE_CALL",
            $"idem={call.IdempotencyKey} => {result}", clock.ElapsedMilliseconds, costUsd: costUsd);
    }

    private void AppendMemory(string corrId, string actorName, IReadOnlyList<string> memoryGroups, AppendMemoryOutbox append)
    {
        var store = append.MemoryName;
        _events.EmitPacket(corrId, actorName, store, "append", "memory");
        _memory.AppendDirect(actorName, memoryGroups, store, append.Entry);
        var view = _events.BroadcastMemorySnapshot(_memory, store, corrId);
        _events.EmitNodeStatus(corrId, store, "success", $"appended ({view?.Canonical.Count})");
        _events.RecordFlight(corrId, $"Memory:{store}", "MEMORY_APPEND", append.Entry);
    }

    private void CurateMemory(string corrId, string actorName, IReadOnlyList<string> memoryGroups, CurateMemoryOutbox curate)
    {
        var store = curate.MemoryName;
        _events.EmitPacket(corrId, actorName, store, "curate", "memory");
        var promoted = _memory.CurateDirect(actorName, memoryGroups, store, curate.Entry);
        _events.BroadcastMemorySnapshot(_memory, store, corrId);
        _events.EmitNodeStatus(corrId, store, "success", $"curated ({promoted})");
        _events.RecordFlight(corrId, $"Memory:{store}", "MEMORY_CURATED", $"promoted={promoted} entry={curate.Entry}");
    }

    private void Escalate(string corrId, string actorName, string key, EscalateOutbox escalation)
    {
        var (role, reason) = (escalation.RoleName, escalation.Reason);
        _events.RecordEscalation($"{role}:{key}:{reason}");
        _events.EmitPacket(corrId, actorName, role, "ESCALATE", "governance");
        _events.EmitNodeStatus(corrId, role, "waiting_role", reason);
        _events.RecordFlight(corrId, $"Escalate:{role}", "ESCALATED", reason);
    }

    private async Task AssignRoleTaskAsync(
        ActorDecl actor, string key, ActorDeliveryBatch batch, ActorDeliveryEffect delivery, RoleTaskOutbox task,
        IOutboxHost host, CancellationToken ct)
    {
        var spec = _instances.Current.Spec;
        var corrId = batch.CorrelationId;
        var declaration = spec.RoleTaskDecls.FirstOrDefault(t => t.Name == task.TaskName);
        var request = new RoleTaskRequest(corrId, actor.Name, task.RoleName, task.TaskName, task.BoundHash,
            declaration is null ? task.ContextArgs : OrgValueTypes.CoerceFields(task.ContextArgs, declaration.Params),
            declaration is null ? null : RoleTaskCodec.BuildSchema(spec, declaration),
            key, actor.KeyBy?.Name, delivery.EffectId, ActorStateSnapshot: batch.ApprovalFields,
            RootEnvelopeId: delivery.Envelope?.RootEnvelopeId);

        using var activity = StartRoleTask(spec.Name, request);
        var response = await host.AssignRoleTaskAsync(request, ct).ConfigureAwait(false);
        activity?.SetTag("org.parked", response.Parked);
        activity?.SetTag("org.timed_out", response.TimedOut);
        activity?.SetTag("org.principal", response.PrincipalId);

        if (response.Parked)
        {
            _events.RecordFlight(corrId, $"RoleTask:{task.RoleName}", "ROLE_TASK_PARKED",
                $"actor={actor.Name}[{key}] task={task.TaskName} hash={task.BoundHash}");
            return;
        }

        var role = string.IsNullOrWhiteSpace(response.ResolvedRole) ? task.RoleName : response.ResolvedRole;
        if (response.TimedOut)
        {
            if (RecordRoleTimeout(corrId, actor.Name, key, role, task.TaskName, task.BoundHash, null, $"rtto_{delivery.EffectId}") is { } timeout)
                await host.SendRoleTimeoutAsync(timeout with { RootEnvelopeId = delivery.Envelope?.RootEnvelopeId }, ct).ConfigureAwait(false);
            return;
        }

        var answer = new Dictionary<string, object?>(response.Response, StringComparer.Ordinal);
        if (declaration is not null
            && !RoleTaskCodec.TryValidateResponse(spec, declaration, response.Response, out answer, out var error))
            throw new InvalidOperationException($"Invalid response for task '{task.TaskName}': {error}");

        _events.EmitNodeStatus(corrId, role, "success", $"Responded {task.TaskName}");
        _events.RecordFlight(corrId, $"Role:{role}", "ROLE_TASK_RESPONDED", $"task={task.TaskName} by={response.PrincipalId}");
        _events.EmitPacket(corrId, role, actor.Name, task.TaskName, "governance");
        await host.SendRoleResponseAsync(delivery.Envelope! with
        {
            Sender = role,
            MsgType = task.TaskName,
            Payload = RoleTaskCodec.MaterializeResponsePayload(actor, key, role, response.PrincipalId, task.BoundHash, answer)
        }, ct).ConfigureAwait(false);
    }

    private Activity? StartRoleTask(string orgName, RoleTaskRequest request)
    {
        var corrId = request.CorrelationId;
        var activity = OrgTelemetry.Source.StartActivity("org.role_task");
        activity?.SetTag("org.name", orgName);
        activity?.SetTag("org.correlation_id", corrId);
        activity?.SetTag("org.actor", request.ActorName);
        activity?.SetTag("org.role", request.RoleName);
        activity?.SetTag("org.task", request.TaskName);
        activity?.SetTag("org.bound_hash", request.BoundHash);
        _events.EmitPacket(corrId, request.ActorName, request.RoleName, $"{request.TaskName} ({request.BoundHash})", "governance");
        _events.EmitNodeStatus(corrId, request.RoleName, "waiting_role", $"Assigned {request.TaskName}");
        _events.EmitNodeStatus(corrId, request.ActorName, "waiting_role", $"Paused on {request.RoleName}");
        _events.RecordFlight(corrId, $"RoleTask:{request.RoleName}", "ROLE_TASK_REQUESTED",
            $"actor={request.ActorName}[{request.ActorKey}] task={request.TaskName} hash={request.BoundHash}");
        return activity;
    }

    /// <summary>
    /// Records that a role missed its SLA. Returns the timeout message to deliver when the actor handles one, and null when
    /// it doesn't or when the task moved on to <paramref name="escalatedToRole"/>.
    /// </summary>
    internal OrgEnvelope? RecordRoleTimeout(
        string corrId, string actorName, string actorKey, string roleName, string taskName, string boundHash,
        string? escalatedToRole, string? envelopeId)
    {
        var task = $"actor={actorName}[{actorKey}] task={taskName} hash={boundHash}";
        if (!string.IsNullOrWhiteSpace(escalatedToRole))
        {
            _events.RecordEscalation($"{roleName}:{actorKey}:sla_escalated->{escalatedToRole}");
            _events.EmitPacket(corrId, roleName, escalatedToRole, $"sla_escalate ({taskName})", "governance");
            _events.EmitNodeStatus(corrId, roleName, "error", $"SLA timed out -> {escalatedToRole}");
            _events.EmitNodeStatus(corrId, escalatedToRole, "waiting_role", $"Escalated from {roleName} ({taskName})");
            _events.RecordFlight(corrId, $"Role:{roleName}", "ROLE_TASK_ESCALATED", $"{task} escalate_to={escalatedToRole}");
            return null;
        }

        _events.EmitNodeStatus(corrId, roleName, "error", $"SLA expired ({taskName})");
        _events.RecordFlight(corrId, $"Role:{roleName}", "ROLE_TASK_EXPIRED", $"{task} action=expire");

        var msgType = OrgStepKernel.RoleTaskTimeoutMsgType(taskName);
        if (_instances.Current.Actors.GetValueOrDefault(actorName) is not { } actor
            || !actor.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == msgType))
        {
            _events.RecordEscalation($"{roleName}:{actorKey}:sla_expired({taskName})");
            return null;
        }
        return new OrgEnvelope(
            envelopeId ?? $"rtto_{ActorStateCodec.Digest("autoorg.rtto.v1", corrId, actorName, actorKey, roleName, taskName, boundHash)[..24]}",
            corrId, OrgStepKernel.RoleTaskTimeoutSender, actorName, msgType,
            RoleTaskCodec.MaterializeTimeoutPayload(actor, actorKey, roleName, taskName, boundHash));
    }

    private static TimeSpan? ParseOptional(string? duration) => duration is null ? null : DurationParser.Parse(duration);

    private static string Every(string? duration) => duration is null ? "" : $" every {duration}";

    private static string KindName(OutboxEffect effect) => effect switch
    {
        InvokeIrreversibleToolOutbox => "irreversible_tool",
        AppendMemoryOutbox => "append_memory",
        CurateMemoryOutbox => "curate_memory",
        ScheduleTimerOutbox => "schedule_timer",
        CancelTimerOutbox => "cancel_timer",
        ScheduleReminderOutbox => "schedule_reminder",
        CancelReminderOutbox => "cancel_reminder",
        EmitMessageOutbox => "emit_message",
        RoleTaskOutbox => "assign_role_task",
        EscalateOutbox => "escalate",
        _ => effect.GetType().Name
    };
}
