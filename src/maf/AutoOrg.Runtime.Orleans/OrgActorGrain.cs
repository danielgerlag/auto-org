using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using Orleans.Timers;

namespace AutoOrg.Runtime.Orleans;

[GenerateSerializer]
public sealed class OrleansEnvelopeDto
{
    [Id(0)] public string EnvelopeId { get; set; } = "";
    [Id(1)] public string CorrelationId { get; set; } = "";
    [Id(2)] public string Sender { get; set; } = "";
    [Id(3)] public string Target { get; set; } = "";
    [Id(4)] public string MsgType { get; set; } = "";
    [Id(5)] public Dictionary<string, string> PayloadJson { get; set; } = new(StringComparer.Ordinal);
    /// <summary>The durable inbox entry whose cascade this envelope belongs to (output attribution), when known.</summary>
    [Id(6)] public string? InboxRootEnvelopeId { get; set; }
}

[GenerateSerializer]
public sealed class PendingOutboxItemDto
{
    [Id(0)] public string Kind { get; set; } = "";
    [Id(1)] public string IdempotencyKey { get; set; } = "";
    [Id(2)] public string TargetOrTool { get; set; } = "";
    [Id(3)] public string OpOrMsgType { get; set; } = "";
    [Id(4)] public Dictionary<string, string> ArgsJson { get; set; } = new(StringComparer.Ordinal);
    [Id(5)] public string CorrelationId { get; set; } = "";
    [Id(6)] public string? InboxRootEnvelopeId { get; set; }
    [Id(7)] public int Attempts { get; set; }
    [Id(8)] public string? LastError { get; set; }
    [Id(9)] public string? TurnEnvelopeId { get; set; }
    [Id(10)] public Guid ItemId { get; set; }
}

[GenerateSerializer]
public sealed class OrleansActorRecord
{
    [Id(0)] public bool Initialized { get; set; }
    [Id(1)] public Dictionary<string, string> FieldsJson { get; set; } = new(StringComparer.Ordinal);
    [Id(2)] public HashSet<string> ProcessedEnvelopeIds { get; set; } = new(StringComparer.Ordinal);
    [Id(3)] public List<PendingOutboxItemDto> PendingOutbox { get; set; } = [];
    [Id(4)] public List<string> Escalations { get; set; } = [];
    [Id(5)] public List<OrleansEnvelopeDto> StashedEnvelopes { get; set; } = [];
    [Id(6)] public string? ActiveBundleJson { get; set; }
    [Id(7)] public Dictionary<string, string> ResolvedRoleTaskGates { get; set; } = new(StringComparer.Ordinal);
    [Id(8)] public long ReminderTickSeq { get; set; }
    [Id(9)] public List<PendingOutboxItemDto> DeadOutbox { get; set; } = [];
    [Id(10)] public HashSet<string> EffectLedger { get; set; } = new(StringComparer.Ordinal);
}

[GenerateSerializer]
public sealed class OrleansCommitResult
{
    [Id(0)] public string Outcome { get; set; } = "";
    [Id(1)] public bool HasPendingWork { get; set; }
    [Id(2)] public List<OrleansEnvelopeDto> UnstashedToReplay { get; set; } = [];
    [Id(3)] public List<PendingOutboxItemDto> CommittedOutbox { get; set; } = [];
}

public interface IOrgActorGrain : IGrainWithStringKey
{
    Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto envelope);
    Task<OrleansCommitResult> CommitEnvelopeAsync(OrleansEnvelopeDto envelope);
    [AlwaysInterleave] Task<string> ReceiveMixedAsync(OrleansEnvelopeDto envelope);
    [AlwaysInterleave] Task<OrleansCommitResult> CommitMixedAsync(OrleansEnvelopeDto envelope);
    Task FlushAndReplayAsync(List<OrleansEnvelopeDto> unstashedToReplay);
    Task AcknowledgeOutboxItemAsync(Guid itemId);
    Task RecordOutboxDispatchFailureAsync(Guid itemId, string error, bool permanent);
    [AlwaysInterleave] Task<int> FlushPendingOutboxAsync();
    Task<OrleansActorRecord> InspectStateAsync();
    Task TriggerReminderForTestAsync(string reminderName);
    Task ResolveSlaTimeoutAsync(string roleName, string taskName, string correlationId, string boundHash);
    Task<bool> MigrateStateAsync(string nextBundleJson, ProofPolicy proofPolicy = ProofPolicy.DevBfs);
}

/// <summary>
/// Reentrant variant of `IOrgActorGrain` for `.aorg` `reentrant actor` declarations.
/// </summary>
public interface IOrgReentrantActorGrain : IOrgActorGrain { }

/// <summary>
/// Stateless worker grain for `.aorg` `stateless actor` declarations (zero persisted state, silo-local horizontal parallelism).
/// Key format: "{ActorName}".
/// </summary>
public interface IOrgStatelessWorkerGrain : IGrainWithStringKey
{
    Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto envelope);
}

/// <summary>Decodes the per-field JSON Orleans persists for payloads and state, restoring declared field types.</summary>
public static class OrleansWire
{
    public static Dictionary<string, object?> Decode(Dictionary<string, string> fieldsJson)
        => fieldsJson.ToDictionary(kv => kv.Key, kv => OrgValueTypes.FromJson(kv.Value, null), StringComparer.Ordinal);

    /// <summary>A payload entering the grain: declared types restored, and rejected when they can't hold it.</summary>
    /// <exception cref="OrgValueTypeException">A declared `Int` field holds something other than a 32-bit integer.</exception>
    public static Dictionary<string, object?> DecodePayload(OrgSpec spec, string msgType, Dictionary<string, string> payloadJson)
    {
        if (spec.Messages.FirstOrDefault(m => m.Name == msgType) is { } msg)
            return OrgValueTypes.CoercePayload(Decode(payloadJson), msg);
        if (spec.RoleTaskDecls.FirstOrDefault(rt => rt.Name == msgType) is { } rt)
        {
            var raw = Decode(payloadJson);
            var coerced = OrgValueTypes.CoerceFields(raw, rt.ResponseFields.Select(f => (f.Name, f.TypeName)));
            foreach (var f in rt.ResponseFields)
                if (f.TypeName == "Int" && coerced.TryGetValue(f.Name, out var v) && v is not (null or int))
                    throw new OrgValueTypeException(rt.Name, f.Name, f.TypeName, v);
            return coerced;
        }
        return Decode(payloadJson);
    }

    /// <summary>
    /// A payload the grain already persisted (a stashed envelope): types restored without rejecting, so one stored
    /// message that a newer rule or spec no longer accepts can't block every later delivery to the actor.
    /// </summary>
    public static Dictionary<string, object?> DecodeStoredPayload(OrgSpec spec, string msgType, Dictionary<string, string> payloadJson)
        => spec.Messages.FirstOrDefault(m => m.Name == msgType) is { } msg
            ? OrgValueTypes.CoerceFields(Decode(payloadJson), msg.Fields)
            : spec.RoleTaskDecls.FirstOrDefault(rt => rt.Name == msgType) is { } rt
                ? OrgValueTypes.CoerceFields(Decode(payloadJson), rt.ResponseFields.Select(f => (f.Name, f.TypeName)))
                : Decode(payloadJson);
}

public static class OrleansOrgRouter
{
    public static Task<string> DeliverAsync(IGrainFactory grains, ActorDecl actor, string entityKey, OrleansEnvelopeDto dto)
    {
        if (actor.IsStateless)
            return grains.GetGrain<IOrgStatelessWorkerGrain>(actor.Name).ReceiveEnvelopeAsync(dto);
        var grain = GetStatefulActor(grains, actor, entityKey);
        return HasReentrantHandlers(actor) ? grain.ReceiveMixedAsync(dto) : grain.ReceiveEnvelopeAsync(dto);
    }

    public static Task ResolveSlaTimeoutAsync(
        IGrainFactory grains, ActorDecl actor, string entityKey, string roleName, string taskName, string correlationId, string boundHash)
    {
        if (actor.IsStateless) return Task.CompletedTask;
        var grain = GetStatefulActor(grains, actor, entityKey);
        return grain.ResolveSlaTimeoutAsync(roleName, taskName, correlationId, boundHash);
    }

    public static Task<OrleansCommitResult> CommitAsync(IGrainFactory grains, ActorDecl actor, string entityKey, OrleansEnvelopeDto dto)
    {
        var grain = GetStatefulActor(grains, actor, entityKey);
        return HasReentrantHandlers(actor) ? grain.CommitMixedAsync(dto) : grain.CommitEnvelopeAsync(dto);
    }

    public static Task FlushAndReplayAsync(IGrainFactory grains, ActorDecl actor, string entityKey, List<OrleansEnvelopeDto> unstashedToReplay)
        => GetStatefulActor(grains, actor, entityKey).FlushAndReplayAsync(unstashedToReplay);

    public static IOrgActorGrain GetStatefulActor(IGrainFactory grains, ActorDecl actor, string entityKey)
        => actor.IsReentrant
            ? grains.GetGrain<IOrgReentrantActorGrain>($"{actor.Name}::{entityKey}")
            : grains.GetGrain<IOrgActorGrain>($"{actor.Name}::{entityKey}");

    // Changing the grain type for handler-only reentrancy would orphan persisted state and reminders.
    internal static bool HasReentrantHandlers(ActorDecl actor)
        => !actor.IsReentrant && actor.Handlers.Any(h => h.IsReentrant);
}

public interface IOrleansEffectHost
{
    Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, PreCommitEffect effect, CancellationToken ct = default);
    Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default);
    Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default);
    Task OnTurnExecutedAsync(string correlationId, string actorName, string entityKey, string msgType, string outcome, CancellationToken ct = default)
        => Task.CompletedTask;
}

/// <summary>
/// Shared Plane 1 Microsoft Orleans Virtual Grain base supporting timers (`RegisterGrainTimer`),
/// durable reminders (`IRemindable`), two-phase outbox persistence, and live bundle migrations.
/// </summary>
public abstract class OrgActorGrainBase(
    OrgBundle bundle,
    IOrleansEffectHost effectHost,
    IReminderRegistry reminderRegistry,
    IPersistentState<OrleansActorRecord> storage,
    ILogger<OrgActorGrainBase>? logger = null)
    : Grain, IOrgActorGrain, IRemindable
{
    public const string OutboxPendingReminder = "aorg-outbox";
    private static readonly TimeSpan OutboxReminderPeriod = TimeSpan.FromMinutes(1);
    private const int OutboxMaxAttempts = 8;

    private OrgBundle _activeBundle = bundle;
    private OrgStepKernel _kernel = new(bundle.Spec);
    private readonly ILogger<OrgActorGrainBase>? _logger = logger;
    private readonly Dictionary<string, IGrainTimer> _grainTimers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private IGrainTimer? _outboxFlushTimer;
    private long _timerSeq;
    private Task<int>? _activeFlushTask;
    private bool _outboxReminderRegistered;
    private int _outboxConsecutiveFailures;

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        try { _outboxFlushTimer?.Dispose(); } catch { }
        _outboxFlushTimer = null;
        foreach (var t in _grainTimers.Values)
        {
            try { t.Dispose(); } catch { }
        }
        _grainTimers.Clear();
        return base.OnDeactivateAsync(reason, cancellationToken);
    }

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(storage.State.ActiveBundleJson))
        {
            _activeBundle = OrgBundle.FromManifestJson(storage.State.ActiveBundleJson, ProofPolicy.DevBfs);
            _kernel = new OrgStepKernel(_activeBundle.Spec);
        }
        if (storage.State.PendingOutbox.Count > 0)
            ScheduleOutboxFlush(TimeSpan.Zero);
        return base.OnActivateAsync(cancellationToken);
    }

    private (string ActorName, string EntityKey, ActorDecl Decl) ResolveIdentity()
    {
        var rawKey = this.GetPrimaryKeyString();
        var sep = rawKey.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) throw new InvalidOperationException($"Invalid OrgActorGrain key '{rawKey}'. Expected 'ActorName::EntityKey'.");
        var actorName = rawKey[..sep];
        var entityKey = rawKey[(sep + 2)..];
        var decl = _activeBundle.Spec.Actors.First(a => a.Name == actorName);
        return (actorName, entityKey, decl);
    }

    public async Task<bool> MigrateStateAsync(string nextBundleJson, ProofPolicy proofPolicy = ProofPolicy.DevBfs)
    {
        var nextBundle = OrgBundle.FromManifestJson(nextBundleJson, proofPolicy);
        if (!nextBundle.CanHotSwapFrom(_activeBundle, proofPolicy, out var reason))
            throw new OrgBundleIntegrityException(reason);

        var (actorName, _, oldDecl) = ResolveIdentity();
        var nextDecl = nextBundle.Spec.Actors.FirstOrDefault(a => a.Name == actorName);
        if (nextDecl is null) return false;

        var mig = nextBundle.Spec.Migrations.FirstOrDefault(m => string.Equals(m.FromVersion, _activeBundle.Spec.Version, StringComparison.Ordinal));
        await _stateLock.WaitAsync();
        try
        {
            var before = CloneRecord(storage.State);
            if (storage.State.Initialized)
            {
                var oldState = RehydrateState(oldDecl);
                var migrated = StateMigrator.MigrateActorState(nextDecl, oldState, mig);
                storage.State.FieldsJson = SerializeFields(migrated.Fields);
                storage.State.ProcessedEnvelopeIds = migrated.ProcessedEnvelopeIds;
                storage.State.StashedEnvelopes = migrated.StashedEnvelopes.Select(ToEnvelopeDto).ToList();
            }
            storage.State.ActiveBundleJson = nextBundleJson;
            await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }
        _activeBundle = nextBundle;
        _kernel = new OrgStepKernel(nextBundle.Spec);
        return true;
    }

    private async Task PersistStateOrRestoreAsync(OrleansActorRecord before)
    {
        try
        {
            await storage.WriteStateAsync();
        }
        catch
        {
            storage.State = before;
            throw;
        }
    }

    private static OrleansActorRecord CloneRecord(OrleansActorRecord src) => new()
    {
        Initialized = src.Initialized,
        FieldsJson = new Dictionary<string, string>(src.FieldsJson, StringComparer.Ordinal),
        ProcessedEnvelopeIds = new HashSet<string>(src.ProcessedEnvelopeIds, StringComparer.Ordinal),
        EffectLedger = new HashSet<string>(src.EffectLedger, StringComparer.Ordinal),
        // Keep item identity across rollback while an interleaved dispatch awaits its result.
        PendingOutbox = [.. src.PendingOutbox],
        Escalations = [.. src.Escalations],
        StashedEnvelopes = [.. src.StashedEnvelopes],
        ActiveBundleJson = src.ActiveBundleJson,
        ResolvedRoleTaskGates = new Dictionary<string, string>(src.ResolvedRoleTaskGates, StringComparer.Ordinal),
        DeadOutbox = [.. src.DeadOutbox],
        ReminderTickSeq = src.ReminderTickSeq
    };

    private static PendingOutboxItemDto CloneOutboxItem(PendingOutboxItemDto item) => new()
    {
        Kind = item.Kind,
        IdempotencyKey = item.IdempotencyKey,
        TargetOrTool = item.TargetOrTool,
        OpOrMsgType = item.OpOrMsgType,
        ArgsJson = new Dictionary<string, string>(item.ArgsJson, StringComparer.Ordinal),
        CorrelationId = item.CorrelationId,
        InboxRootEnvelopeId = item.InboxRootEnvelopeId,
        Attempts = item.Attempts,
        LastError = item.LastError,
        TurnEnvelopeId = item.TurnEnvelopeId,
        ItemId = item.ItemId
    };

    public Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto dto)
        => ReceiveEnvelopeCoreAsync(dto, allowLegacyUnverifiedPayload: false);

    public Task<string> ReceiveMixedAsync(OrleansEnvelopeDto dto) => ReceiveEnvelopeAsync(dto);

    public Task<OrleansCommitResult> CommitMixedAsync(OrleansEnvelopeDto dto) => CommitEnvelopeAsync(dto);

    private async Task<string> ReceiveEnvelopeCoreAsync(OrleansEnvelopeDto dto, bool allowLegacyUnverifiedPayload)
    {
        var commit = await CommitEnvelopeCoreAsync(dto, allowLegacyUnverifiedPayload);
        if (commit.HasPendingWork && (commit.CommittedOutbox.Count > 0 || commit.Outcome == "DuplicateIgnored"))
            ScheduleOutboxFlush(TimeSpan.Zero);
        foreach (var unstashed in commit.UnstashedToReplay)
            await ReceiveEnvelopeCoreAsync(unstashed, allowLegacyUnverifiedPayload: true);
        return commit.Outcome;
    }

    public Task<OrleansCommitResult> CommitEnvelopeAsync(OrleansEnvelopeDto dto)
        => CommitEnvelopeCoreAsync(dto, allowLegacyUnverifiedPayload: false);

    private async Task<OrleansCommitResult> CommitEnvelopeCoreAsync(OrleansEnvelopeDto dto, bool allowLegacyUnverifiedPayload)
    {
        var (actorName, entityKey, decl) = ResolveIdentity();

        Dictionary<string, object?> decodedPayload;
        try
        {
            decodedPayload = OrleansWire.DecodePayload(_activeBundle.Spec, dto.MsgType, dto.PayloadJson);
        }
        catch (OrgValueTypeException) when (allowLegacyUnverifiedPayload)
        {
            await effectHost.OnTurnExecutedAsync(dto.CorrelationId, actorName, entityKey, dto.MsgType, "LegacyUnverifiedReplay");
            decodedPayload = OrleansWire.DecodeStoredPayload(_activeBundle.Spec, dto.MsgType, dto.PayloadJson);
        }

        var env = new OrgEnvelope(
            dto.EnvelopeId, dto.CorrelationId, dto.Sender, dto.Target, dto.MsgType,
            decodedPayload,
            dto.InboxRootEnvelopeId);

        string? roleTaskGateId = null;
        if (_activeBundle.Spec.RoleTaskDecls.Any(rt => rt.Name == dto.MsgType)
            && env.Payload.TryGetValue("role", out var gateRole) && gateRole is not null)
        {
            var gateHash = env.Payload.GetValueOrDefault("hash")?.ToString() ?? "";
            roleTaskGateId = $"sla:{gateRole}:{dto.MsgType}:{dto.CorrelationId}:{gateHash}";
        }

        StepOutcome step;
        bool hasPendingOutbox = false;
        bool roleTaskGateExpired = false;
        List<PendingOutboxItemDto> committedOutbox = [];

        // Coordinate snapshot-to-commit evaluation under _stateLock so concurrent [Reentrant] turns
        // never evaluate from the same state snapshot and overwrite each other's writes.
        // Mixed actors share one grain. Only the selected reentrant handler may yield the lock.
        await _stateLock.WaitAsync();
        var lockHeld = true;
        try
        {
            if (roleTaskGateId is not null
                && storage.State.ResolvedRoleTaskGates.TryGetValue(roleTaskGateId, out var resolved)
                && string.Equals(resolved, "TIMED_OUT", StringComparison.Ordinal))
            {
                roleTaskGateExpired = true;
                step = new GuardBlocked("RoleTaskGateExpired");
            }
            else
            {
                var session = _kernel.BeginTurn(decl, entityKey, RehydrateState(decl), env);
                bool reentrant = decl.IsReentrant || session.Handler.IsReentrant;
                step = session.Advance();

                // Phase 1: Pre-Commit Effect Loop over copy-on-write draft
                while (step is NeedPreCommitEffect need)
                {
                    if (reentrant)
                    {
                        _stateLock.Release();
                        lockHeld = false;
                    }
                    var val = await effectHost.ExecutePreCommitAsync(dto.CorrelationId, actorName, need.Effect);
                    if (reentrant)
                    {
                        await _stateLock.WaitAsync();
                        lockHeld = true;
                        session.RebaseState(RehydrateState(decl));
                    }
                    step = session.Resume(need.ContinuationId, val);
                }

                switch (step)
                {
                    case DuplicateEnvelopeIgnored:
                        hasPendingOutbox = storage.State.PendingOutbox.Count > 0;
                        if (hasPendingOutbox)
                            await EnsureOutboxReminderAsync();
                        break;

                    case Stashed stashed:
                        {
                            var before = CloneRecord(storage.State);
                            storage.State.Initialized = true;
                            storage.State.FieldsJson = SerializeFields(stashed.UpdatedState.Fields);
                            storage.State.ProcessedEnvelopeIds = stashed.UpdatedState.ProcessedEnvelopeIds;
                            storage.State.StashedEnvelopes = stashed.UpdatedState.StashedEnvelopes.Select(ToEnvelopeDto).ToList();
                            await PersistStateOrRestoreAsync(before);
                            break;
                        }

                    case Committed committed:
                        {
                            var newOutboxItems = committed.Outbox
                                .Where(o => o is not (ScheduleTimerOutbox or CancelTimerOutbox))
                                .Select((o, idx) => WithRoot(ToOutboxDto(o, dto.CorrelationId, dto.EnvelopeId, idx, committed.NewState.Fields), dto))
                                .ToList();

                            // Register durable wake-up BEFORE persisting pending outbox items so a crash between
                            // WriteStateAsync and reminder registration can never strand durable work.
                            if (newOutboxItems.Count > 0)
                                await EnsureOutboxReminderAsync();

                            // Phase 2A: Persist NewState + ProcessedEnvelopeId + PendingOutbox ATOMICALLY BEFORE external side effects!
                            var before = CloneRecord(storage.State);
                            storage.State.Initialized = true;
                            storage.State.FieldsJson = SerializeFields(committed.NewState.Fields);
                            storage.State.ProcessedEnvelopeIds = committed.NewState.ProcessedEnvelopeIds;
                            storage.State.EffectLedger = committed.NewState.EffectLedger;
                            storage.State.StashedEnvelopes = committed.NewState.StashedEnvelopes.Select(ToEnvelopeDto).ToList();
                            storage.State.PendingOutbox.AddRange(newOutboxItems);
                            if (roleTaskGateId is not null)
                                storage.State.ResolvedRoleTaskGates[roleTaskGateId] = "RESPONDED";
                            await PersistStateOrRestoreAsync(before);
                            hasPendingOutbox = storage.State.PendingOutbox.Count > 0;
                            committedOutbox = newOutboxItems;
                            break;
                        }
                }
            }
        }
        finally
        {
            if (lockHeld) _stateLock.Release();
        }

        if (roleTaskGateExpired)
        {
            await effectHost.OnTurnExecutedAsync(dto.CorrelationId, actorName, entityKey, dto.MsgType, "RoleTaskGateExpired");
            return new OrleansCommitResult { Outcome = "RoleTaskGateExpired" };
        }

        await effectHost.OnTurnExecutedAsync(dto.CorrelationId, actorName, entityKey, dto.MsgType, step.GetType().Name);

        switch (step)
        {
            case DuplicateEnvelopeIgnored:
                return new OrleansCommitResult
                {
                    Outcome = "DuplicateIgnored",
                    HasPendingWork = hasPendingOutbox
                };

            case GuardBlocked:
                return new OrleansCommitResult { Outcome = "GuardBlocked" };

            case ContractViolation cv:
                throw new OrgSecurityViolationException($"{cv.Code}: {cv.Detail}");

            case Stashed:
                return new OrleansCommitResult { Outcome = "Stashed" };

            case Committed committed:
                // Cancel matching SLA reminder when a role_task response commits!
                if (roleTaskGateId is not null)
                {
                    var rem = await reminderRegistry.GetReminder(this.GetGrainId(), roleTaskGateId);
                    if (rem is not null)
                        await reminderRegistry.UnregisterReminder(this.GetGrainId(), rem);
                }

                // Register real Orleans SLA Reminders for any `assign` role_task outbox items!
                foreach (var req in committed.Outbox.OfType<RoleTaskOutbox>())
                {
                    var roleDecl = _activeBundle.Spec.Roles.FirstOrDefault(r => r.Name == req.RoleName);
                    var slaDue = ParseSlaDuration(roleDecl?.SlaDuration);
                    await reminderRegistry.RegisterOrUpdateReminder(
                        this.GetGrainId(),
                        reminderName: $"sla:{req.RoleName}:{req.TaskName}:{dto.CorrelationId}:{req.BoundHash}",
                        dueTime: slaDue,
                        period: slaDue);
                }

                // Ephemeral Grain Timers (`schedule_timer` / `cancel_timer`); durable reminders flush via PendingOutbox for crash safety!
                foreach (var eff in committed.Outbox)
                {
                    if (eff is ScheduleTimerOutbox st)
                        RegisterOrleansTimer(actorName, entityKey, decl, dto.CorrelationId, st);
                    else if (eff is CancelTimerOutbox ctOut)
                        CancelOrleansTimer(ctOut.TimerName);
                }

                var replay = committed.UnstashedToReplay.Select(ToEnvelopeDto).ToList();
                return new OrleansCommitResult
                {
                    Outcome = "Committed",
                    HasPendingWork = hasPendingOutbox || replay.Count > 0,
                    UnstashedToReplay = replay,
                    CommittedOutbox = committedOutbox
                };

            default:
                return new OrleansCommitResult { Outcome = step.GetType().Name };
        }
    }

    public async Task FlushAndReplayAsync(List<OrleansEnvelopeDto> unstashedToReplay)
    {
        // Phase 2B: Flush persisted Outbox (if this crashes, WriteStateAsync already committed safely for replay!)
        await FlushPendingOutboxAsync();

        // Phase 2C: Replay any unstashed envelopes whose condition may now be satisfied!
        foreach (var unstashed in unstashedToReplay)
            await ReceiveEnvelopeCoreAsync(unstashed, allowLegacyUnverifiedPayload: true);
    }

    public async Task AcknowledgeOutboxItemAsync(Guid itemId)
    {
        if (itemId == Guid.Empty) throw new ArgumentException("Outbox item ID is required.", nameof(itemId));
        await _stateLock.WaitAsync();
        try
        {
            var index = storage.State.PendingOutbox.FindIndex(item => item.ItemId == itemId);
            if (index < 0) return;
            var before = CloneRecord(storage.State);
            storage.State.PendingOutbox.RemoveAt(index);
            await PersistStateOrRestoreAsync(before);
            if (storage.State.PendingOutbox.Count == 0)
                await StopOutboxReminderAsync();
        }
        finally { _stateLock.Release(); }
    }

    private void ScheduleOutboxFlush(TimeSpan delay)
    {
        if (_activeFlushTask is not null && delay == TimeSpan.Zero)
            return;
        try { _outboxFlushTimer?.Dispose(); } catch { }
        _outboxFlushTimer = this.RegisterGrainTimer(
            _ => RunBackgroundOutboxFlushAsync(),
            new GrainTimerCreationOptions
            {
                DueTime = delay,
                Period = Timeout.InfiniteTimeSpan,
                Interleave = true
            });
    }

    private async Task RunBackgroundOutboxFlushAsync()
    {
        // Background flush outlives the turn that scheduled it; do not carry a stale caller RequestContext.
        RequestContext.Clear();
        try
        {
            await FlushPendingOutboxAsync();
            _outboxConsecutiveFailures = 0;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Background outbox flush failed for grain {GrainId}; pending items will be retried", this.GetGrainId());
            bool hasPending;
            await _stateLock.WaitAsync();
            try
            {
                hasPending = storage.State.PendingOutbox.Count > 0;
                if (hasPending)
                {
                    try { await EnsureOutboxReminderAsync(); } catch { }
                }
            }
            finally { _stateLock.Release(); }

            if (hasPending)
            {
                _outboxConsecutiveFailures = Math.Min(_outboxConsecutiveFailures + 1, 6);
                var delayMs = Math.Min(5000, 100 * (1 << (_outboxConsecutiveFailures - 1)));
                ScheduleOutboxFlush(TimeSpan.FromMilliseconds(delayMs));
            }
        }
    }

    private async Task EnsureOutboxReminderAsync()
    {
        if (_outboxReminderRegistered) return;
        await reminderRegistry.RegisterOrUpdateReminder(
            this.GetGrainId(),
            reminderName: OutboxPendingReminder,
            dueTime: OutboxReminderPeriod,
            period: OutboxReminderPeriod);
        _outboxReminderRegistered = true;
    }

    private async Task StopOutboxReminderAsync()
    {
        var existing = await reminderRegistry.GetReminder(this.GetGrainId(), OutboxPendingReminder);
        if (existing is not null)
            await reminderRegistry.UnregisterReminder(this.GetGrainId(), existing);
        _outboxReminderRegistered = false;
    }

    public async Task<int> FlushPendingOutboxAsync()
    {
        // On [Reentrant] grains or [AlwaysInterleave] flush calls, concurrent callers await the in-flight flush
        // rather than returning 0 early while their own committed outbox items are still queued.
        while (_activeFlushTask is { } running)
            await running;

        var task = DrainPendingOutboxCoreAsync();
        _activeFlushTask = task;
        try
        {
            return await task;
        }
        finally
        {
            if (ReferenceEquals(_activeFlushTask, task))
                _activeFlushTask = null;
        }
    }

    private async Task<int> DrainPendingOutboxCoreAsync()
    {
        var (actorName, entityKey, _) = ResolveIdentity();
        int flushed = 0;
        while (true)
        {
            PendingOutboxItemDto next;
            await _stateLock.WaitAsync();
            try
            {
                if (storage.State.PendingOutbox.Count == 0)
                {
                    await StopOutboxReminderAsync();
                    return flushed;
                }
                await EnsureOutboxReminderAsync();
                next = storage.State.PendingOutbox[0];
            }
            finally { _stateLock.Release(); }

            var corr = string.IsNullOrEmpty(next.CorrelationId) ? entityKey : next.CorrelationId;
            try
            {
                if (next.Kind == "schedule_reminder")
                {
                    var due = DurationParser.Parse(next.OpOrMsgType);
                    var hasEvery = !string.IsNullOrWhiteSpace(next.IdempotencyKey);
                    var period = hasEvery ? DurationParser.Parse(next.IdempotencyKey) : due;
                    var remPrefix = hasEvery ? "aorgr" : "aorg1";
                    var otherPfx = hasEvery ? "aorg1" : "aorgr";
                    var staleOther = await reminderRegistry.GetReminder(this.GetGrainId(), $"{otherPfx}:{next.TargetOrTool}");
                    if (staleOther is not null)
                        await reminderRegistry.UnregisterReminder(this.GetGrainId(), staleOther);
                    await reminderRegistry.RegisterOrUpdateReminder(
                        this.GetGrainId(),
                        reminderName: $"{remPrefix}:{next.TargetOrTool}",
                        dueTime: due < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : due,
                        period: period < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : period);
                }
                else if (next.Kind == "cancel_reminder")
                {
                    foreach (var pfx in new[] { "aorg1", "aorgr" })
                    {
                        var r = await reminderRegistry.GetReminder(this.GetGrainId(), $"{pfx}:{next.TargetOrTool}");
                        if (r is not null)
                            await reminderRegistry.UnregisterReminder(this.GetGrainId(), r);
                    }
                }
                else
                {
                    await effectHost.DispatchOutboxItemAsync(corr, actorName, entityKey, next);
                }
            }
            catch (Exception ex)
            {
                if (await RecordOutboxFailureAsync(next, next.ItemId, ex.Message, ex is UnknownEmitTargetException))
                    continue;
                throw;
            }

            await _stateLock.WaitAsync();
            try
            {
                if (storage.State.PendingOutbox.Count > 0 && ReferenceEquals(storage.State.PendingOutbox[0], next))
                {
                    var before = CloneRecord(storage.State);
                    storage.State.PendingOutbox.RemoveAt(0);
                    await PersistStateOrRestoreAsync(before);
                }
            }
            finally { _stateLock.Release(); }
            flushed++;
        }
    }

    public async Task RecordOutboxDispatchFailureAsync(Guid itemId, string error, bool permanent)
    {
        if (itemId == Guid.Empty) throw new ArgumentException("Outbox item ID is required.", nameof(itemId));
        var dead = await RecordOutboxFailureAsync(null, itemId, error, permanent);
        if (!dead && storage.State.PendingOutbox.Count > 0)
        {
            _outboxConsecutiveFailures = Math.Min(_outboxConsecutiveFailures + 1, 6);
            var delayMs = Math.Min(5000, 100 * (1 << (_outboxConsecutiveFailures - 1)));
            ScheduleOutboxFlush(TimeSpan.FromMilliseconds(delayMs));
        }
    }

    private async Task<bool> RecordOutboxFailureAsync(PendingOutboxItemDto? item, Guid itemId, string error, bool permanent)
    {
        await _stateLock.WaitAsync();
        try
        {
            var index = storage.State.PendingOutbox.FindIndex(candidate =>
                ReferenceEquals(candidate, item) || (itemId != Guid.Empty && candidate.ItemId == itemId));
            if (index < 0) return true;

            var failed = CloneOutboxItem(storage.State.PendingOutbox[index]);
            failed.Attempts++;
            failed.LastError = error;
            // Legacy rows lack a turn ID: retry an irreversible effect rather than release an unidentifiable suffix.
            var dead = permanent || (failed.Attempts >= OutboxMaxAttempts
                && (failed.Kind != "irreversible_tool" || failed.TurnEnvelopeId is not null));
            var before = CloneRecord(storage.State);
            if (dead)
            {
                storage.State.PendingOutbox.RemoveAt(index);
                storage.State.DeadOutbox.Add(failed);
                if (failed.Kind == "irreversible_tool" && failed.TurnEnvelopeId is not null)
                {
                    for (var i = index; i < storage.State.PendingOutbox.Count;)
                    {
                        var pending = storage.State.PendingOutbox[i];
                        if (pending.TurnEnvelopeId != failed.TurnEnvelopeId)
                        {
                            i++;
                            continue;
                        }
                        var skipped = CloneOutboxItem(pending);
                        skipped.LastError = $"Not dispatched because an irreversible effect from turn '{failed.TurnEnvelopeId}' failed.";
                        storage.State.PendingOutbox.RemoveAt(i);
                        storage.State.DeadOutbox.Add(skipped);
                    }
                }
            }
            else
            {
                storage.State.PendingOutbox[index] = failed;
            }
            await PersistStateOrRestoreAsync(before);
            var (actorName, entityKey, _) = ResolveIdentity();
            OrgTelemetry.OrleansFlushFailures.Add(1,
                new KeyValuePair<string, object?>("org.name", _activeBundle.Spec.Name),
                new KeyValuePair<string, object?>("org.actor", actorName),
                new KeyValuePair<string, object?>("effect.kind", failed.Kind));
            if (dead)
            {
                OrgTelemetry.DeliveryBatchDeadLettered.Add(1,
                    new KeyValuePair<string, object?>("org.actor", actorName),
                    new KeyValuePair<string, object?>("org.permanent", permanent));
                _logger?.LogError(
                    "Dead-lettered Orleans outbox item {ItemId} for {Actor}[{EntityKey}] after {Attempts} attempts (correlationId={CorrelationId}): {Error}",
                    failed.ItemId, actorName, entityKey, failed.Attempts, failed.CorrelationId, error);
            }
            else
                _logger?.LogWarning(
                    "Orleans outbox item {ItemId} for {Actor}[{EntityKey}] failed on attempt {Attempt} (correlationId={CorrelationId}); retrying: {Error}",
                    failed.ItemId, actorName, entityKey, failed.Attempts, failed.CorrelationId, error);
            if (dead && storage.State.PendingOutbox.Count == 0)
                await StopOutboxReminderAsync();
            return dead;
        }
        finally { _stateLock.Release(); }
    }

    public Task<OrleansActorRecord> InspectStateAsync() => Task.FromResult(storage.State);

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName == OutboxPendingReminder)
        {
            bool hasPending;
            await _stateLock.WaitAsync();
            try
            {
                hasPending = storage.State.PendingOutbox.Count > 0;
                if (!hasPending)
                    await StopOutboxReminderAsync();
            }
            finally { _stateLock.Release(); }

            if (hasPending)
                ScheduleOutboxFlush(TimeSpan.Zero);
            return;
        }

        if (reminderName.StartsWith("sla:", StringComparison.Ordinal))
        {
            var parts = reminderName.Split(':', 5);
            var roleName = parts.Length > 1 ? parts[1] : "UnknownRole";
            var taskName = parts.Length > 2 ? parts[2] : "";
            var corrId = parts.Length > 3 ? parts[3] : "";
            var boundHash = parts.Length > 4 ? parts[4] : "";
            await ResolveSlaTimeoutCoreAsync(reminderName, roleName, taskName, corrId, boundHash, notifyEffectHost: true);
            return;
        }

        if (reminderName.StartsWith("aorg1:", StringComparison.Ordinal) || reminderName.StartsWith("aorgr:", StringComparison.Ordinal))
        {
            bool oneShot = reminderName.StartsWith("aorg1:", StringComparison.Ordinal);
            var parts = reminderName.Split(':', 3);
            var rName = parts.Length > 1 ? parts[1] : "";
            var corrId = parts.Length > 2 ? parts[2] : "";
            var (actorName, entityKey, decl) = ResolveIdentity();

            var payloadJson = new Dictionary<string, string>(StringComparer.Ordinal);
            if (decl.KeyBy is not null)
                payloadJson[decl.KeyBy.Name] = System.Text.Json.JsonSerializer.Serialize(entityKey);

            var tickId = status.CurrentTickTime == default
                ? $"rem_{rName}_{++storage.State.ReminderTickSeq}"
                : $"rem_{rName}_{status.CurrentTickTime.Ticks}";

            await ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = tickId,
                CorrelationId = string.IsNullOrWhiteSpace(corrId) ? entityKey : corrId,
                Sender = OrgStepKernel.ReminderSender,
                Target = actorName,
                MsgType = OrgStepKernel.ReminderMsgType(rName),
                PayloadJson = payloadJson
            });

            if (oneShot)
            {
                var rem = await reminderRegistry.GetReminder(this.GetGrainId(), reminderName);
                if (rem is not null)
                    await reminderRegistry.UnregisterReminder(this.GetGrainId(), rem);
            }
        }
    }

    private void RegisterOrleansTimer(string actorName, string entityKey, ActorDecl decl, string corrId, ScheduleTimerOutbox st)
    {
        CancelOrleansTimer(st.TimerName);
        var due = DurationParser.Parse(st.AfterDuration);
        var period = st.EveryDuration is not null ? DurationParser.Parse(st.EveryDuration) : Timeout.InfiniteTimeSpan;
        var timer = this.RegisterGrainTimer(
            async ct =>
            {
                var payloadJson = new Dictionary<string, string>(StringComparer.Ordinal);
                if (decl.KeyBy is not null)
                    payloadJson[decl.KeyBy.Name] = System.Text.Json.JsonSerializer.Serialize(entityKey);
                await ReceiveEnvelopeAsync(new OrleansEnvelopeDto
                {
                    EnvelopeId = $"tmr_{st.TimerName}_{++_timerSeq}",
                    CorrelationId = corrId,
                    Sender = OrgStepKernel.TimerSender,
                    Target = actorName,
                    MsgType = OrgStepKernel.TimerMsgType(st.TimerName),
                    PayloadJson = payloadJson
                });
                if (st.EveryDuration is null)
                    CancelOrleansTimer(st.TimerName);
            },
            new GrainTimerCreationOptions { DueTime = due, Period = period, Interleave = decl.IsReentrant || OrleansOrgRouter.HasReentrantHandlers(decl) });
        _grainTimers[st.TimerName] = timer;
    }

    private void CancelOrleansTimer(string timerName)
    {
        if (_grainTimers.Remove(timerName, out var existing))
        {
            try { existing.Dispose(); } catch { }
        }
    }

    public Task TriggerReminderForTestAsync(string reminderName)
        => ReceiveReminder(reminderName, default);

    public Task ResolveSlaTimeoutAsync(string roleName, string taskName, string correlationId, string boundHash)
        => ResolveSlaTimeoutCoreAsync($"sla:{roleName}:{taskName}:{correlationId}:{boundHash}", roleName, taskName, correlationId, boundHash, notifyEffectHost: false);

    private async Task ResolveSlaTimeoutCoreAsync(
        string reminderName, string roleName, string taskName, string corrId, string boundHash, bool notifyEffectHost)
    {
        // Mutual exclusion with role_task response & idempotency across duplicate reminder ticks / silo failover
        if (storage.State.ResolvedRoleTaskGates.ContainsKey(reminderName))
        {
            var stale = await reminderRegistry.GetReminder(this.GetGrainId(), reminderName);
            if (stale is not null)
                await reminderRegistry.UnregisterReminder(this.GetGrainId(), stale);
            return;
        }

        var (actorName, entityKey, decl) = ResolveIdentity();
        var role = _activeBundle.Spec.Roles.FirstOrDefault(r => r.Name == roleName);
        var escalateTarget = role?.TimeoutAction == "escalate" && !string.IsNullOrWhiteSpace(role.EscalateTarget)
            ? role.EscalateTarget
            : null;
        var outcome = escalateTarget is not null
            ? $"sla_escalated->{escalateTarget}"
            : "sla_expired";

        await _stateLock.WaitAsync();
        try
        {
            if (storage.State.ResolvedRoleTaskGates.ContainsKey(reminderName))
                return;
            var before = CloneRecord(storage.State);
            storage.State.ResolvedRoleTaskGates[reminderName] = "TIMED_OUT";
            storage.State.Escalations.Add($"{roleName}:{outcome}");
            await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }

        if (escalateTarget is not null && !string.Equals(escalateTarget, roleName, StringComparison.Ordinal))
        {
            var nextReminder = $"sla:{escalateTarget}:{taskName}:{corrId}:{boundHash}";
            if (!storage.State.ResolvedRoleTaskGates.ContainsKey(nextReminder))
            {
                var nextRole = _activeBundle.Spec.Roles.FirstOrDefault(r => r.Name == escalateTarget);
                var nextDue = ParseSlaDuration(nextRole?.SlaDuration);
                await reminderRegistry.RegisterOrUpdateReminder(
                    this.GetGrainId(),
                    reminderName: nextReminder,
                    dueTime: nextDue,
                    period: nextDue);
            }
        }
        else if (!string.IsNullOrEmpty(taskName))
        {
            var timeoutMsgType = OrgStepKernel.RoleTaskTimeoutMsgType(taskName);
            if (decl.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == timeoutMsgType))
            {
                var tp = RoleTaskCodec.MaterializeTimeoutPayload(decl, entityKey, roleName, taskName, boundHash);
                await ReceiveEnvelopeAsync(new OrleansEnvelopeDto
                {
                    EnvelopeId = $"rtto_{ActorStateCodec.Digest("autoorg.rtto.v1", corrId, actorName, entityKey, roleName, taskName, boundHash)[..24]}",
                    CorrelationId = string.IsNullOrWhiteSpace(corrId) ? entityKey : corrId,
                    Sender = OrgStepKernel.RoleTaskTimeoutSender,
                    Target = actorName,
                    MsgType = timeoutMsgType,
                    PayloadJson = SerializeFields(tp)
                });
            }
        }

        if (notifyEffectHost)
            await effectHost.RecordSlaEscalationAsync(corrId, actorName, entityKey, roleName, outcome);

        var rem = await reminderRegistry.GetReminder(this.GetGrainId(), reminderName);
        if (rem is not null)
            await reminderRegistry.UnregisterReminder(this.GetGrainId(), rem);
    }

    private ActorInstanceState RehydrateState(ActorDecl decl)
    {
        if (!storage.State.Initialized)
            return ActorInstanceState.CreateInitial(decl);
        var fields = OrgValueTypes.CoerceFields(OrleansWire.Decode(storage.State.FieldsJson), decl.StateFields);
        var stashed = storage.State.StashedEnvelopes.Select(d => new OrgEnvelope(
            d.EnvelopeId, d.CorrelationId, d.Sender, d.Target, d.MsgType,
            OrleansWire.DecodeStoredPayload(_activeBundle.Spec, d.MsgType, d.PayloadJson),
            d.InboxRootEnvelopeId)).ToList();
        return new ActorInstanceState(fields, new HashSet<string>(storage.State.ProcessedEnvelopeIds, StringComparer.Ordinal), stashed,
            new HashSet<string>(storage.State.EffectLedger, StringComparer.Ordinal));
    }

    private static OrleansEnvelopeDto ToEnvelopeDto(OrgEnvelope env) => new()
    {
        EnvelopeId = env.EnvelopeId,
        CorrelationId = env.CorrelationId,
        Sender = env.Sender,
        Target = env.Target,
        MsgType = env.MsgType,
        PayloadJson = SerializeFields(env.Payload.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal)),
        InboxRootEnvelopeId = env.RootEnvelopeId
    };

    private static TimeSpan ParseSlaDuration(string? sla)
    {
        if (string.IsNullOrWhiteSpace(sla) || sla.Length < 2) return TimeSpan.FromMinutes(1);
        var unit = sla[^1];
        if (!int.TryParse(sla[..^1], out var n) || n <= 0) return TimeSpan.FromMinutes(1);
        var ts = unit switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            'd' => TimeSpan.FromDays(n),
            _ => TimeSpan.FromMinutes(1)
        };
        // Orleans Reminders require >= 1 minute dueTime/period
        return ts < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : ts;
    }

    private static Dictionary<string, string> SerializeFields(Dictionary<string, object?> fields)
        => fields.ToDictionary(
            kv => kv.Key,
            kv => System.Text.Json.JsonSerializer.Serialize(kv.Value is IEnumerable<string> set ? set.ToArray() : kv.Value),
            StringComparer.Ordinal);

    private static PendingOutboxItemDto WithRoot(PendingOutboxItemDto item, OrleansEnvelopeDto source)
    {
        item.InboxRootEnvelopeId = source.InboxRootEnvelopeId;
        item.TurnEnvelopeId = source.EnvelopeId;
        item.ItemId = Guid.NewGuid();
        return item;
    }

    private static PendingOutboxItemDto ToOutboxDto(
        OutboxEffect eff, string correlationId, string sourceEnvelopeId, int ordinal, Dictionary<string, object?> stateFields) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => new PendingOutboxItemDto
        {
            Kind = "irreversible_tool",
            IdempotencyKey = irr.IdempotencyKey,
            TargetOrTool = irr.ToolName,
            OpOrMsgType = irr.OpName,
            ArgsJson = SerializeFields(irr.NamedArgs.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal)),
            CorrelationId = correlationId
        },
        EmitMessageOutbox em => new PendingOutboxItemDto
        {
            Kind = "emit",
            IdempotencyKey = $"emit:{sourceEnvelopeId}:{ordinal}:{em.Target}:{em.MsgType}",
            TargetOrTool = em.Target,
            OpOrMsgType = em.MsgType,
            ArgsJson = SerializeFields(em.Payload),
            CorrelationId = correlationId
        },
        RoleTaskOutbox rt => new PendingOutboxItemDto
        {
            Kind = "assign_role_task",
            IdempotencyKey = $"roletask:{sourceEnvelopeId}:{ordinal}",
            TargetOrTool = rt.RoleName,
            OpOrMsgType = $"{rt.TaskName}|{rt.BoundHash}",
            ArgsJson = SerializeFields(rt.ContextArgs.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal)),
            CorrelationId = correlationId
        },
        AppendMemoryOutbox am => new PendingOutboxItemDto
        {
            Kind = "append_memory",
            TargetOrTool = am.MemoryName,
            OpOrMsgType = am.Entry,
            CorrelationId = correlationId
        },
        CurateMemoryOutbox cm => new PendingOutboxItemDto
        {
            Kind = "curate_memory",
            TargetOrTool = cm.MemoryName,
            OpOrMsgType = cm.Entry,
            CorrelationId = correlationId
        },
        EscalateOutbox esc => new PendingOutboxItemDto
        {
            Kind = "escalate",
            TargetOrTool = esc.RoleName,
            OpOrMsgType = esc.Reason,
            CorrelationId = correlationId
        },
        ScheduleReminderOutbox sr => new PendingOutboxItemDto
        {
            Kind = "schedule_reminder",
            IdempotencyKey = sr.EveryDuration ?? "",
            TargetOrTool = sr.ReminderName,
            OpOrMsgType = sr.AfterDuration,
            CorrelationId = correlationId
        },
        CancelReminderOutbox cr => new PendingOutboxItemDto
        {
            Kind = "cancel_reminder",
            TargetOrTool = cr.ReminderName,
            OpOrMsgType = "",
            CorrelationId = correlationId
        },
        _ => throw new NotSupportedException(eff.GetType().Name)
    };
}

/// <summary>
/// Standard single-threaded Plane 1 Microsoft Orleans Virtual Grain (`actor`).
/// Key format: "{ActorName}::{EntityKey}".
/// </summary>
public sealed class OrgActorGrain(
    OrgBundle bundle,
    IOrleansEffectHost effectHost,
    IReminderRegistry reminderRegistry,
    [PersistentState("orgActor", "AutoOrgStore")] IPersistentState<OrleansActorRecord> storage,
    ILogger<OrgActorGrainBase>? logger = null)
    : OrgActorGrainBase(bundle, effectHost, reminderRegistry, storage, logger)
{
}

/// <summary>
/// Reentrant Plane 1 Microsoft Orleans Virtual Grain (`reentrant actor`), interleaving turns across external awaits.
/// Key format: "{ActorName}::{EntityKey}".
/// </summary>
[Reentrant]
public sealed class OrgReentrantActorGrain(
    OrgBundle bundle,
    IOrleansEffectHost effectHost,
    IReminderRegistry reminderRegistry,
    [PersistentState("orgActor", "AutoOrgStore")] IPersistentState<OrleansActorRecord> storage,
    ILogger<OrgActorGrainBase>? logger = null)
    : OrgActorGrainBase(bundle, effectHost, reminderRegistry, storage, logger), IOrgReentrantActorGrain
{
}

/// <summary>
/// Stateless worker grain (`stateless actor`): zero persistence, automatic silo-local horizontal parallelism.
/// Key format: "{ActorName}".
/// </summary>
[StatelessWorker]
public sealed class OrgStatelessWorkerGrain(
    OrgBundle bundle,
    IOrleansEffectHost effectHost)
    : Grain, IOrgStatelessWorkerGrain
{
    private readonly OrgStepKernel _kernel = new(bundle.Spec);

    public async Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto dto)
    {
        var actorName = this.GetPrimaryKeyString();
        var decl = bundle.Spec.Actors.First(a => a.Name == actorName);
        var emptyState = ActorInstanceState.CreateInitial(decl);
        var env = new OrgEnvelope(
            dto.EnvelopeId, dto.CorrelationId, dto.Sender, dto.Target, dto.MsgType,
            OrleansWire.DecodePayload(bundle.Spec, dto.MsgType, dto.PayloadJson));

        var session = _kernel.BeginTurn(decl, OrgStepKernel.StatelessKey, emptyState, env);
        var step = session.Advance();
        while (step is NeedPreCommitEffect need)
        {
            var val = await effectHost.ExecutePreCommitAsync(dto.CorrelationId, actorName, need.Effect);
            step = session.Resume(need.ContinuationId, val);
        }

        await effectHost.OnTurnExecutedAsync(dto.CorrelationId, actorName, OrgStepKernel.StatelessKey, dto.MsgType, step.GetType().Name);
        switch (step)
        {
            case GuardBlocked:
                return "GuardBlocked";
            case ContractViolation cv:
                throw new OrgSecurityViolationException($"{cv.Code}: {cv.Detail}");
            case Committed committed:
                int ordinal = 0;
                foreach (var eff in committed.Outbox)
                {
                    if (eff is ScheduleTimerOutbox or CancelTimerOutbox or ScheduleReminderOutbox or CancelReminderOutbox)
                        continue;
                    var item = ToStatelessOutboxDto(eff, dto.CorrelationId, dto.EnvelopeId, ordinal++);
                    item.InboxRootEnvelopeId = dto.InboxRootEnvelopeId;
                    await effectHost.DispatchOutboxItemAsync(dto.CorrelationId, actorName, OrgStepKernel.StatelessKey, item);
                }
                return "Committed";
            default:
                return step.GetType().Name;
        }
    }

    private static PendingOutboxItemDto ToStatelessOutboxDto(OutboxEffect eff, string correlationId, string sourceEnvelopeId, int ordinal) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => new PendingOutboxItemDto
        {
            Kind = "irreversible_tool",
            IdempotencyKey = irr.IdempotencyKey,
            TargetOrTool = irr.ToolName,
            OpOrMsgType = irr.OpName,
            ArgsJson = irr.NamedArgs.ToDictionary(k => k.Key, k => System.Text.Json.JsonSerializer.Serialize(k.Value), StringComparer.Ordinal),
            CorrelationId = correlationId
        },
        EmitMessageOutbox em => new PendingOutboxItemDto
        {
            Kind = "emit",
            IdempotencyKey = $"emit:{sourceEnvelopeId}:{ordinal}:{em.Target}:{em.MsgType}",
            TargetOrTool = em.Target,
            OpOrMsgType = em.MsgType,
            ArgsJson = em.Payload.ToDictionary(k => k.Key, k => System.Text.Json.JsonSerializer.Serialize(k.Value), StringComparer.Ordinal),
            CorrelationId = correlationId
        },
        AppendMemoryOutbox am => new PendingOutboxItemDto { Kind = "append_memory", TargetOrTool = am.MemoryName, OpOrMsgType = am.Entry, CorrelationId = correlationId },
        CurateMemoryOutbox cm => new PendingOutboxItemDto { Kind = "curate_memory", TargetOrTool = cm.MemoryName, OpOrMsgType = cm.Entry, CorrelationId = correlationId },
        EscalateOutbox esc => new PendingOutboxItemDto { Kind = "escalate", TargetOrTool = esc.RoleName, OpOrMsgType = esc.Reason, CorrelationId = correlationId },
        RoleTaskOutbox rt => new PendingOutboxItemDto
        {
            Kind = "assign_role_task", IdempotencyKey = $"roletask:{sourceEnvelopeId}:{ordinal}",
            TargetOrTool = rt.RoleName, OpOrMsgType = $"{rt.TaskName}|{rt.BoundHash}",
            ArgsJson = rt.ContextArgs.ToDictionary(k => k.Key, k => System.Text.Json.JsonSerializer.Serialize(k.Value), StringComparer.Ordinal),
            CorrelationId = correlationId
        },
        _ => throw new NotSupportedException(eff.GetType().Name)
    };
}
