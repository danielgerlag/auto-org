using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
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
    /// <summary>Hops between the external message and this envelope, for `[delivery] max_hops`.</summary>
    [Id(7)] public int HopCount { get; set; }
    /// <summary>
    /// The sender keeps this message in a stored outbox and sends it again when the call fails. A receiver at its
    /// `[delivery.targets]` limit may then answer with <see cref="ActorBusyException"/> instead of making the sender wait.
    /// </summary>
    [Id(8)] public bool FromOutbox { get; set; }
    /// <summary>The sender tried before. The message then goes ahead of others at a receiver with a limit.</summary>
    [Id(9)] public bool IsRetry { get; set; }
    /// <summary>When the sender's stored effect first failed, so that a stateless actor doesn't repeat a tool call that is too old.</summary>
    [Id(10)] public DateTimeOffset? FirstFailedAtUtc { get; set; }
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
    [Id(11)] public OrleansEnvelopeDto? ReplayEnvelope { get; set; }
    /// <summary>For `assign_role_task`, the actor state its turn committed, shown to the person who decides.</summary>
    [Id(12)] public Dictionary<string, string>? ActorStateJson { get; set; }
    /// <summary>The hop count of the envelope whose turn committed this item. An emit is one hop further.</summary>
    [Id(13)] public int HopCount { get; set; }
    /// <summary>How often the receiver was at its `[delivery.targets]` limit. These don't count as <see cref="Attempts"/>.
    /// A deferral alone isn't written to storage, so a restarted grain can forget it. Its next try then queues like a first one.</summary>
    [Id(14)] public int Deferrals { get; set; }
    /// <summary>How many of <see cref="Attempts"/> were <see cref="DeliveryFailureKind.Limited"/>.</summary>
    [Id(15)] public int LimitedAttempts { get; set; }
    /// <summary>A requeue keeps it unless somebody confirmed, because that is how old the tool's idempotency key is.</summary>
    [Id(16)] public DateTimeOffset? FirstFailedAtUtc { get; set; }
    /// <summary>The grain doesn't try the item before this time, on any silo.</summary>
    [Id(17)] public DateTimeOffset? NextAttemptAtUtc { get; set; }
    /// <summary>Whether its turn has a tool call, also when that was delivered already. Later tool calls wait for the whole turn.</summary>
    [Id(18)] public bool TurnCallsTool { get; set; }
    /// <summary>Original external emit order, independent of a tool turn's requeue position. Zero is a legacy item.</summary>
    [Id(19)] public long ExternalOutputOrder { get; set; }

    /// <summary>Whether this item was sent before, and not delivered.</summary>
    public bool IsRetry => Attempts > 0 || Deferrals > 0;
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
    // Keyed by declaration name so rescheduling replaces the prior correlation.
    [Id(12)] public Dictionary<string, string>? ReminderCorrelations { get; set; }
    [Id(10)] public HashSet<string> EffectLedger { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Failed item of the tool turn that must be requeued or explicitly released before later calls.</summary>
    [Id(11)] public Guid? HeldToolItemId { get; set; }
    /// <summary>Dead external output that must be requeued or explicitly released before later external outputs.</summary>
    [Id(13)] public Guid? HeldExternalItemId { get; set; }
    /// <summary>Last assigned external emit order; persisted with the turn that introduced it.</summary>
    [Id(14)] public long ExternalOutputOrder { get; set; }
}

[GenerateSerializer]
public sealed class OrleansCommitResult
{
    [Id(0)] public string Outcome { get; set; } = "";
    [Id(1)] public bool HasPendingWork { get; set; }
    [Id(2)] public List<OrleansEnvelopeDto> UnstashedToReplay { get; set; } = [];
    [Id(3)] public List<PendingOutboxItemDto> CommittedOutbox { get; set; } = [];
}

/// <summary>What an operator's request did to a failed outbox item.</summary>
public enum OutboxItemChange
{
    Done,
    NotFound,
    /// <summary>The item isn't dead, or isn't retrying, as the operation expects.</summary>
    WrongStatus,
    /// <summary>The retry window is over and delivering it could repeat a tool call, so someone has to check first.</summary>
    NeedsConfirmation,
    /// <summary>A delivery attempt is running, and may still succeed.</summary>
    Delivering
}

/// <param name="Items">How many items changed: the rest of a turn follows the item that failed.</param>
[GenerateSerializer]
public readonly record struct OutboxItemResult(OutboxItemChange Change, int Items = 0);

public interface IOrgActorGrain : IGrainWithStringKey
{
    Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto envelope);
    Task<OrleansCommitResult> CommitEnvelopeAsync(OrleansEnvelopeDto envelope);
    [AlwaysInterleave] Task<string> ReceiveMixedAsync(OrleansEnvelopeDto envelope);
    [AlwaysInterleave] Task<OrleansCommitResult> CommitMixedAsync(OrleansEnvelopeDto envelope);
    Task FlushAndReplayAsync(List<OrleansEnvelopeDto> unstashedToReplay);
    Task AcknowledgeOutboxItemAsync(Guid itemId);
    /// <summary>
    /// Queues a dead-lettered effect again, with the later effects of its turn that were not dispatched because of it. They keep
    /// their order and idempotency keys. A held turn resumes ahead of later tool turns. Other turns join the tail. Pass the item ID of any of them.
    /// </summary>
    /// <param name="confirmed">Someone checked that repeating its tool call is safe. The retry window starts again then.</param>
    Task<OutboxItemResult> RequeueDeadOutboxAsync(Guid itemId, bool confirmed = false);
    /// <summary>Allow later calls or external outputs to overtake a dead turn. Its items remain dead and can still be inspected.</summary>
    Task<OutboxItemResult> ReleaseDeadToolHoldAsync(Guid itemId);
    /// <summary>Tries a failed item now instead of at its next attempt.</summary>
    Task<OutboxItemResult> RetryOutboxItemNowAsync(Guid itemId);
    /// <summary>Stops retrying an item and parks it with the rest of its turn, so it can be requeued.</summary>
    Task<OutboxItemResult> StopRetryingOutboxItemAsync(Guid itemId);
    /// <summary>
    /// Delivers what is due in the grain's outbox and returns how many items were delivered. Throws when something is left: an
    /// effect failed, waits for its next attempt (<see cref="OutboxWaitingException"/>), or met a busy receiver. The grain tries
    /// those again by itself. A dead-lettered turn doesn't count: look for those in <see cref="OrleansActorRecord.DeadOutbox"/>.
    /// </summary>
    [AlwaysInterleave] Task<int> FlushPendingOutboxAsync();
    Task<OrleansActorRecord> InspectStateAsync();
    Task TriggerReminderForTestAsync(string reminderName);
    Task ResolveSlaTimeoutAsync(string roleName, string taskName, string correlationId, string boundHash);
    /// <summary>
    /// Moves this grain to another bundle with the same contract. Returns false when that bundle doesn't declare the actor.
    /// </summary>
    /// <exception cref="OrgBundleIntegrityException">The bundle changes the contract or doesn't meet the host's proof policy.</exception>
    Task<bool> MigrateStateAsync(string nextBundleJson);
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

/// <summary>What a grain's turn decided.</summary>
/// <param name="LawSha256">The bundle it ran under, which can differ from the silo's after a migration.</param>
/// <param name="StateBefore">The actor's state when the turn began. Don't change it.</param>
/// <param name="EffectResults">The results of its pre-commit effects, in order.</param>
/// <param name="RebasedStates">For a reentrant turn, the state it continued from after each of those effects. Empty for others.</param>
public sealed record OrleansTurn(
    OrgEnvelope Envelope, string ActorName, string EntityKey, string LawSha256,
    ActorInstanceState StateBefore, IReadOnlyList<object?> EffectResults, IReadOnlyList<ActorInstanceState> RebasedStates, StepOutcome Outcome)
{
    public TimeSpan Elapsed { get; init; }
}

public interface IOrleansEffectHost
{
    Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, string entityKey, PreCommitEffect effect, CancellationToken ct = default);
    Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default);
    /// <summary>Whether a delivery that failed with this error can succeed later. Override it to know the errors of your adapters.</summary>
    DeliveryFailureKind KindOf(Exception error) => DeliveryFailures.KindOf(error);

    /// <summary>
    /// An outbox item failed, is late, was given up or was changed by an operator. <paramref name="eventKind"/> is the flight
    /// event of the spec, such as <c>OUTBOX_BATCH_DEAD</c>, and <paramref name="errorType"/> what a failure threw.
    /// </summary>
    void OnOutboxEvent(string actorName, string entityKey, PendingOutboxItemDto item, string eventKind, string detail, string? errorType) { }

    Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default);

    /// <summary>A stateful grain is about to run a turn.</summary>
    void OnTurnStarted(OrgEnvelope envelope, string actorName) { }

    /// <summary>
    /// A stateful grain's turn has its outcome and is about to commit. No other turn of the grain can commit in between, so calls
    /// have the order of the grain's turns. For a stateless grain, its effects have not been dispatched yet. An exception fails the turn.
    /// </summary>
    void OnTurnDecided(OrleansTurn turn) { }

    /// <summary>
    /// A turn finished with <paramref name="outcome"/>: a stateful one has committed, a stateless one has dispatched its
    /// effects. <paramref name="elapsed"/> covers the handler, not the commit or the effects after it.
    /// </summary>
    Task OnTurnExecutedAsync(OrgEnvelope envelope, string actorName, string entityKey, StepOutcome outcome, TimeSpan elapsed, CancellationToken ct = default)
        => Task.CompletedTask;
}

/// <summary>
/// Shared Plane 1 Microsoft Orleans Virtual Grain base supporting timers (`RegisterGrainTimer`),
/// durable reminders (`IRemindable`), two-phase outbox persistence, and live bundle migrations.
/// </summary>
public abstract class OrgActorGrainBase(
    OrleansActorSettings settings,
    IOrleansEffectHost effectHost,
    IReminderRegistry reminderRegistry,
    IPersistentState<OrleansActorRecord> storage,
    ILogger<OrgActorGrainBase>? logger = null)
    : Grain, IOrgActorGrain, IRemindable
{
    public const string OutboxPendingReminder = "aorg-outbox";
    private static readonly TimeSpan OutboxReminderPeriod = TimeSpan.FromMinutes(1);
    /// <summary>The gate's response arrived while the grain was stopped and will be delivered again, so the gate can't time out yet.</summary>
    private const string ResponseHeld = "RESPONSE_HELD";

    private readonly OrleansActorSettings _settings = settings;
    private OrgBundle _activeBundle = settings.Bundle;
    /// <summary>The stored bundle, when the host doesn't accept it. <see cref="_activeBundle"/> doesn't apply to this grain then.</summary>
    private BundleAdmission? _rejected;
    private OrgStepKernel? _kernel = settings.Kernel;
    private readonly ILogger<OrgActorGrainBase>? _logger = logger;
    private readonly Dictionary<string, IGrainTimer> _grainTimers = new(StringComparer.Ordinal);
    private readonly ActorUpgradeGate _upgrades = new();
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private IGrainTimer? _outboxFlushTimer;
    private Task<int>? _activeFlushTask;
    private bool _outboxReminderRegistered;
    private int _outboxConsecutiveStops;
    /// <summary>The item whose delivery is running.</summary>
    private PendingOutboxItemDto? _delivering;
    /// <summary>
    /// Items that were given up, but whose move to the dead ones couldn't be stored. Only the move is repeated, not the delivery.
    /// </summary>
    private readonly Dictionary<Guid, (PendingOutboxItemDto Failed, string ErrorType, bool Permanent)> _unparked = [];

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

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        await AssignLegacyExternalOrdersAsync().WaitAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(storage.State.ActiveBundleJson))
        {
            // Built on the first turn: the overrides may have changed since this bundle was stored. A grain they no longer
            // fit rejects its messages, but can still be inspected, deliver its outbox and migrate to a bundle they fit.
            _kernel = null;
            var admission = await _settings.AdmitAsync(storage.State.ActiveBundleJson).WaitAsync(cancellationToken);
            if (admission is { Refusal: null, Bundle: { } accepted })
                _activeBundle = accepted;
            else
            {
                // Failing the activation would also prevent the migration that repairs the grain.
                _rejected = admission;
                var (actorName, entityKey) = ParseKey();
                _logger?.LogError(
                    "{Actor}[{EntityKey}] is stopped: the host does not accept its stored bundle. {PendingOutbox} pending outbox items are held until it is migrated: {Reason}",
                    actorName, entityKey, storage.State.PendingOutbox.Count, admission.Refusal);
            }
        }
        if (storage.State.PendingOutbox.Count > 0)
            ScheduleOutboxFlush(TimeSpan.Zero);
        await base.OnActivateAsync(cancellationToken);
    }

    private async Task AssignLegacyExternalOrdersAsync()
    {
        var state = storage.State;
        if (state.ExternalOutputOrder != 0) return;
        var heldExternal = state.DeadOutbox.Find(i => i.ItemId == state.HeldExternalItemId);
        var heldTool = state.DeadOutbox.Find(i => i.ItemId == state.HeldToolItemId);
        // A held tool turn can contain an external emit that was parked behind it; it still precedes pending followers.
        // The held external turn, when different, precedes it if that is the order recorded in the legacy dead list.
        var held = state.DeadOutbox.Where(i => (heldTool is not null && IsSameTurn(i, heldTool))
            || (heldExternal is not null && IsSameTurn(i, heldExternal))).ToArray();
        var legacy = held
            .Concat(state.PendingOutbox).Concat(state.DeadOutbox)
            .Where(i => IsExternal(i) && i.ExternalOutputOrder == 0)
            .DistinctBy(i => i.ItemId).ToArray();
        if (legacy.Length == 0) return;
        var before = CloneRecord(state);
        foreach (var item in legacy)
        {
            var ordered = CloneOutboxItem(item);
            ordered.ExternalOutputOrder = ++state.ExternalOutputOrder;
            var pending = state.PendingOutbox.IndexOf(item);
            if (pending >= 0) state.PendingOutbox[pending] = ordered;
            var dead = state.DeadOutbox.IndexOf(item);
            if (dead >= 0) state.DeadOutbox[dead] = ordered;
        }
        await PersistStateOrRestoreAsync(before);
    }

    private OrgStepKernel ActiveKernel
    {
        get
        {
            ThrowIfRejected();
            return _kernel ??= _settings.CreateKernel(_activeBundle.Spec);
        }
    }

    private void ThrowIfRejected()
    {
        if (_rejected is null) return;
        var (actorName, entityKey) = ParseKey();
        throw new ActorBundleRejectedException(
            $"{actorName}[{entityKey}] is stopped until it is migrated: the host does not accept its stored bundle. {_rejected.Refusal}");
    }

    private (string ActorName, string EntityKey) ParseKey()
    {
        var rawKey = this.GetPrimaryKeyString();
        var sep = rawKey.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) throw new InvalidOperationException($"Invalid OrgActorGrain key '{rawKey}'. Expected 'ActorName::EntityKey'.");
        return (rawKey[..sep], rawKey[(sep + 2)..]);
    }

    private (string ActorName, string EntityKey, ActorDecl Decl) ResolveIdentity()
    {
        var (actorName, entityKey) = ParseKey();
        return (actorName, entityKey, _activeBundle.Spec.Actors.First(a => a.Name == actorName));
    }

    public async Task<bool> MigrateStateAsync(string nextBundleJson)
    {
        var admission = await _settings.AdmitAsync(nextBundleJson);
        if (admission is not { Refusal: null, Bundle: { } nextBundle })
            throw new OrgBundleIntegrityException(admission.Refusal ?? "The bundle can't be read.");

        // Wait outside the state lock so suspended turns can reacquire it to commit.
        using var paused = await _upgrades.PauseTurnsAsync(CancellationToken.None, admitWhileDraining: true);
        var (actorName, entityKey) = ParseKey();
        // A rejected bundle still says how to read the state it left. It decides nothing else here.
        var current = _rejected is null ? _activeBundle : _rejected.Bundle
            ?? throw new ActorBundleRejectedException(
                $"{actorName}[{entityKey}] can't be migrated, because its stored bundle can't be read. Restore its stored record from a backup. {_rejected.Refusal}");
        if (!nextBundle.KeepsContractOf(current, out var reason))
            throw new OrgBundleIntegrityException(reason);
        _settings.CheckWorkspaceLocks(nextBundle.Spec);
        var nextKernel = _settings.CreateKernel(nextBundle.Spec);

        var oldDecl = current.Spec.Actors.FirstOrDefault(a => a.Name == actorName)
            ?? throw new OrgBundleIntegrityException($"The current bundle of {actorName}[{entityKey}] doesn't declare that actor.");
        var nextDecl = nextBundle.Spec.Actors.FirstOrDefault(a => a.Name == actorName);
        if (nextDecl is null) return false;

        var mig = nextBundle.Spec.Migrations.FirstOrDefault(m => string.Equals(m.FromVersion, current.Spec.Version, StringComparison.Ordinal));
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
        _kernel = nextKernel;
        if (_rejected is not null)
        {
            _rejected = null;
            _logger?.LogInformation("{Actor}[{EntityKey}] runs again after its migration to version {Version}", actorName, entityKey, nextBundle.Spec.Version);
            if (storage.State.PendingOutbox.Count > 0)
                ScheduleOutboxFlush(TimeSpan.Zero);
        }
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
        ReminderCorrelations = src.ReminderCorrelations is null ? null : new(src.ReminderCorrelations, StringComparer.Ordinal),
        ActiveBundleJson = src.ActiveBundleJson,
        ResolvedRoleTaskGates = new Dictionary<string, string>(src.ResolvedRoleTaskGates, StringComparer.Ordinal),
        DeadOutbox = [.. src.DeadOutbox],
        HeldToolItemId = src.HeldToolItemId,
        HeldExternalItemId = src.HeldExternalItemId,
        ExternalOutputOrder = src.ExternalOutputOrder,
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
        ItemId = item.ItemId,
        ReplayEnvelope = item.ReplayEnvelope,
        ActorStateJson = item.ActorStateJson,
        HopCount = item.HopCount,
        Deferrals = item.Deferrals,
        LimitedAttempts = item.LimitedAttempts,
        FirstFailedAtUtc = item.FirstFailedAtUtc,
        NextAttemptAtUtc = item.NextAttemptAtUtc,
        TurnCallsTool = item.TurnCallsTool,
        ExternalOutputOrder = item.ExternalOutputOrder
    };

    public async Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto dto)
    {
        var commit = await CommitEnvelopeAsync(dto);
        if (commit.HasPendingWork)
            ScheduleOutboxFlush(TimeSpan.Zero);
        return commit.Outcome;
    }

    public Task<string> ReceiveMixedAsync(OrleansEnvelopeDto dto) => ReceiveEnvelopeAsync(dto);

    public Task<OrleansCommitResult> CommitMixedAsync(OrleansEnvelopeDto dto) => CommitEnvelopeAsync(dto);

    public async Task<OrleansCommitResult> CommitEnvelopeAsync(OrleansEnvelopeDto dto)
    {
        OrleansCommitResult result;
        try { result = await CommitEnvelopeCoreAsync(dto, replay: null); }
        catch (Exception ex)
        {
            // Delivering the response again can't succeed. After any other failure it can, so the gate stays held.
            if (ex is OrgSecurityViolationException or OrgAclDeniedException or OrgValueTypeException) await ReleaseHeldGateAsync(dto);
            // The sender can be on another silo, where the exception has lost some of what tells whether it can pass.
            DeliveryFailures.MarkKind(ex, effectHost.KindOf(ex));
            throw;
        }
        // A commit has replaced the mark. Any other outcome means that the response changed nothing.
        await ReleaseHeldGateAsync(dto);
        return result;
    }

    private async Task<OrleansCommitResult> CommitEnvelopeCoreAsync(OrleansEnvelopeDto dto, PendingOutboxItemDto? replay)
    {
        if (_rejected is not null) await HoldRoleTaskResponseAsync(dto);
        ThrowIfRejected();
        // Before anything is read from the bundle, because a migration can replace it during the wait. A replay is stored in this
        // grain's own outbox, so it can be deferred too.
        using var limit = await _settings.AcquireTurnAsync(
            ParseKey().ActorName, fromOutbox: replay is not null || dto.FromOutbox, isRetry: replay?.IsRetry ?? dto.IsRetry);
        using var turn = await _upgrades.EnterTurnAsync(CancellationToken.None);
        var (actorName, entityKey, decl) = ResolveIdentity();

        var env = new OrgEnvelope(
            dto.EnvelopeId, dto.CorrelationId, dto.Sender, dto.Target, dto.MsgType,
            OrleansWire.DecodePayload(_activeBundle.Spec, dto.MsgType, dto.PayloadJson),
            dto.InboxRootEnvelopeId);

        string? roleTaskGateId = null;
        if (_activeBundle.Spec.RoleTaskDecls.Any(rt => rt.Name == dto.MsgType)
            && env.Payload.TryGetValue("role", out var gateRole) && gateRole is not null)
            roleTaskGateId = RoleTaskGateId(gateRole, dto, env.Payload);

        StepOutcome step;
        TimeSpan elapsed;
        bool hasPendingOutbox = false;
        bool roleTaskGateExpired = false;
        List<PendingOutboxItemDto> committedOutbox = [];
        List<OrleansEnvelopeDto> unstashed = [];

        // Coordinate snapshot-to-commit evaluation under _stateLock so concurrent [Reentrant] turns
        // never evaluate from the same state snapshot and overwrite each other's writes.
        // Mixed actors share one grain. Only the selected reentrant handler may yield the lock.
        await _stateLock.WaitAsync();
        var lockHeld = true;
        using var activity = OrgTelemetry.StartTurn(_activeBundle.Spec.Name, _activeBundle.LawSha256, actorName, entityKey, env);
        try
        {
            // Admission must observe the result of the durable acknowledgement, never
            // the tentative changes made while its write is still in flight.
            if (replay is null && env.Sender == OrgStepKernel.ReminderSender &&
                env.MsgType.StartsWith(OrgStepKernel.ReminderMsgType(""), StringComparison.Ordinal))
            {
                var name = env.MsgType[OrgStepKernel.ReminderMsgType("").Length..];
                var correlation = storage.State.ReminderCorrelations?.GetValueOrDefault(name);
                if (correlation == "" || storage.State.PendingOutbox.Exists(item => item.TargetOrTool == name &&
                    item.Kind is "schedule_reminder" or "cancel_reminder"))
                    return new OrleansCommitResult { Outcome = "ReminderDeferred" };
                if (correlation is not null)
                {
                    dto.CorrelationId = correlation;
                    env = env with { CorrelationId = correlation };
                    activity?.SetTag("org.correlation_id", correlation);
                }
            }
            effectHost.OnTurnStarted(env, actorName);
            var started = Stopwatch.GetTimestamp();
            if (roleTaskGateId is not null
                && storage.State.ResolvedRoleTaskGates.TryGetValue(roleTaskGateId, out var resolved)
                && string.Equals(resolved, "TIMED_OUT", StringComparison.Ordinal))
            {
                roleTaskGateExpired = true;
                step = new GuardBlocked("RoleTaskGateExpired");
                elapsed = Stopwatch.GetElapsedTime(started);
            }
            else
            {
                var stateBefore = RehydrateState(decl);
                var lawSha256 = _activeBundle.LawSha256;
                OrgStepKernel.TurnSession session;
                try { session = ActiveKernel.BeginTurn(decl, entityKey, stateBefore, env); }
                catch (OrgAclDeniedException ex)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    throw;
                }
                var effectResults = new List<object?>();
                var rebasedStates = new List<ActorInstanceState>();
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
                    var val = await effectHost.ExecutePreCommitAsync(dto.CorrelationId, actorName, entityKey, need.Effect);
                    effectResults.Add(val);
                    if (reentrant)
                    {
                        await _stateLock.WaitAsync();
                        lockHeld = true;
                        rebasedStates.Add(RehydrateState(decl));
                        session.RebaseState(rebasedStates[^1]);
                    }
                    step = session.Resume(need.ContinuationId, val);
                }
                elapsed = Stopwatch.GetElapsedTime(started);
                effectHost.OnTurnDecided(new OrleansTurn(env, actorName, entityKey, lawSha256, stateBefore, effectResults, rebasedStates, step) { Elapsed = elapsed });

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
                            // A re-stash has no processed ID. Consume its replay in the same write.
                            if (replay is not null) storage.State.PendingOutbox.Remove(replay);
                            await PersistStateOrRestoreAsync(before);
                            break;
                        }

                    case Committed committed:
                        {
                            var newOutboxItems = committed.Outbox
                                .Select((effect, ordinal) => (effect, ordinal))
                                .Where(x => x.effect is not (ScheduleTimerOutbox or CancelTimerOutbox))
                                .Select(x => WithRoot(ToOutboxDto(x.effect, _activeBundle.Spec.Name, actorName, entityKey, dto, x.ordinal, committed.NewState), dto))
                                .ToList();
                            var callsTool = newOutboxItems.Exists(item => item.Kind == "irreversible_tool");
                            foreach (var item in newOutboxItems) item.TurnCallsTool = callsTool;
                            unstashed = committed.UnstashedToReplay.Select(ToEnvelopeDto).ToList();
                            foreach (var envelope in unstashed) envelope.HopCount = dto.HopCount;

                            // Register durable wake-up BEFORE persisting pending outbox items so a crash between
                            // WriteStateAsync and reminder registration can never strand durable work.
                            hasPendingOutbox = newOutboxItems.Count > 0 || unstashed.Count > 0;
                            if (hasPendingOutbox)
                                await EnsureOutboxReminderAsync();

                            // Phase 2A: Persist NewState + ProcessedEnvelopeId + PendingOutbox ATOMICALLY BEFORE external side effects!
                            var before = CloneRecord(storage.State);
                            foreach (var item in newOutboxItems.Where(IsExternal))
                                item.ExternalOutputOrder = ++storage.State.ExternalOutputOrder;
                            storage.State.Initialized = true;
                            storage.State.FieldsJson = SerializeFields(committed.NewState.Fields);
                            storage.State.ProcessedEnvelopeIds = committed.NewState.ProcessedEnvelopeIds;
                            storage.State.EffectLedger = committed.NewState.EffectLedger;
                            storage.State.StashedEnvelopes = committed.NewState.StashedEnvelopes.Select(ToEnvelopeDto).ToList();
                            if (replay is not null) storage.State.PendingOutbox.Remove(replay);
                            storage.State.PendingOutbox.AddRange(newOutboxItems);
                            foreach (var envelope in unstashed)
                                storage.State.PendingOutbox.Add(new PendingOutboxItemDto
                                {
                                    Kind = "stash_replay",
                                    ItemId = Guid.NewGuid(),
                                    // The releasing turn owns failure ordering, not the stashed input.
                                    TurnEnvelopeId = dto.EnvelopeId,
                                    InboxRootEnvelopeId = envelope.InboxRootEnvelopeId,
                                    CorrelationId = envelope.CorrelationId,
                                    ReplayEnvelope = envelope,
                                    TurnCallsTool = callsTool
                                });
                            if (roleTaskGateId is not null)
                                storage.State.ResolvedRoleTaskGates[roleTaskGateId] = "RESPONDED";
                            await PersistStateOrRestoreAsync(before);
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

        // Host callbacks run outside the admission barrier and may themselves request an upgrade.
        turn.Dispose();
        activity?.SetTag("org.outcome", step.GetType().Name);
        await effectHost.OnTurnExecutedAsync(env, actorName, entityKey, step, elapsed);
        if (roleTaskGateExpired)
            return new OrleansCommitResult { Outcome = "RoleTaskGateExpired" };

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

                // Ephemeral Grain Timers (`timer` / `cancel timer`); durable reminders flush via PendingOutbox for crash safety!
                foreach (var eff in committed.Outbox)
                {
                    if (eff is ScheduleTimerOutbox st)
                        RegisterOrleansTimer(actorName, entityKey, decl, dto.CorrelationId, st);
                    else if (eff is CancelTimerOutbox ctOut)
                        CancelOrleansTimer(ctOut.TimerName);
                }

                return new OrleansCommitResult
                {
                    Outcome = "Committed",
                    HasPendingWork = hasPendingOutbox,
                    UnstashedToReplay = unstashed,
                    CommittedOutbox = committedOutbox
                };

            default:
                return new OrleansCommitResult { Outcome = step.GetType().Name };
        }
    }

    /// <summary>
    /// Starts the deadline of a role task that was just assigned. An assignment that is still queued or dead has none, because
    /// nobody was asked yet.
    /// </summary>
    private async Task StartRoleSlaAsync(PendingOutboxItemDto assignment)
    {
        var task = assignment.OpOrMsgType.Split('|', 2);
        var gateId = $"sla:{assignment.TargetOrTool}:{task[0]}:{assignment.CorrelationId}:{task.ElementAtOrDefault(1)}";
        // The answer can be faster than this. A reminder that is registered anyway removes itself on its first tick.
        if (storage.State.ResolvedRoleTaskGates.GetValueOrDefault(gateId) is not (null or ResponseHeld)) return;
        var due = ParseSlaDuration(_activeBundle.Spec.Roles.FirstOrDefault(r => r.Name == assignment.TargetOrTool)?.SlaDuration);
        await reminderRegistry.RegisterOrUpdateReminder(this.GetGrainId(), gateId, dueTime: due, period: due);
    }

    private static string RoleTaskGateId(object role, OrleansEnvelopeDto dto, IReadOnlyDictionary<string, object?> payload)
        => $"sla:{role}:{dto.MsgType}:{dto.CorrelationId}:{payload.GetValueOrDefault("hash")}";

    /// <summary>
    /// A stopped grain refuses a role task response, which its sender keeps and delivers again. Without this mark, an overdue
    /// reminder could time the gate out first after the recovery, and the person's decision would be lost.
    /// </summary>
    private async Task HoldRoleTaskResponseAsync(OrleansEnvelopeDto dto)
    {
        // The rejected bundle has the contract that its senders used, unless it can't be read.
        if ((_rejected?.Bundle ?? _activeBundle).Spec.RoleTaskDecls.All(rt => rt.Name != dto.MsgType)) return;
        var payload = OrleansWire.Decode(dto.PayloadJson);
        if (payload.GetValueOrDefault("role") is not string role || role != dto.Sender) return;
        await _stateLock.WaitAsync();
        try
        {
            var before = CloneRecord(storage.State);
            if (storage.State.ResolvedRoleTaskGates.TryAdd(RoleTaskGateId(role, dto, payload), ResponseHeld))
                await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }
    }

    /// <summary>The held response has had its turn: if its gate is still open, it can time out again.</summary>
    private async Task ReleaseHeldGateAsync(OrleansEnvelopeDto dto)
    {
        if (!storage.State.ResolvedRoleTaskGates.ContainsValue(ResponseHeld)) return;
        var payload = OrleansWire.Decode(dto.PayloadJson);
        if (payload.GetValueOrDefault("role") is not string role) return;
        var gateId = RoleTaskGateId(role, dto, payload);
        await _stateLock.WaitAsync();
        try
        {
            if (storage.State.ResolvedRoleTaskGates.GetValueOrDefault(gateId) != ResponseHeld) return;
            var before = CloneRecord(storage.State);
            storage.State.ResolvedRoleTaskGates.Remove(gateId);
            await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }
    }

    // The handoff can be retried after recovery. Only the durable queue owns replay work.
    public Task FlushAndReplayAsync(List<OrleansEnvelopeDto> unstashedToReplay)
        => FlushPendingOutboxAsync();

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
            else
                ScheduleOutboxFlush(TimeSpan.Zero);  // Others may have waited for it.
        }
        finally { _stateLock.Release(); }
    }

    private void ScheduleOutboxFlush(TimeSpan delay)
    {
        // Its outbox waits for the migration. The reminder stays, so that a host that accepts the bundle again delivers it.
        if (_rejected is not null) return;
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
            await FlushAsync();
        }
        // A failed effect was recorded, and ReportWaiting or ParkAsync logs it when a person should know.
        catch (Exception ex) when (IsDeferral(ex) || ex is OutboxWaitingException or EffectFailedException)
        {
            _logger?.LogDebug("Outbox flush of grain {GrainId} is deferred: {Reason}", this.GetGrainId(), ex.Message);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Background outbox flush failed for grain {GrainId}; items that are still pending will be retried", this.GetGrainId());
        }
    }

    /// <summary>
    /// Wakes the grain for its next attempt. The timer is lost when the grain is deactivated or moves. The reminder then
    /// activates it again within a minute.
    /// </summary>
    /// <param name="stopped">A busy receiver or the grain's storage stopped the whole outbox, rather than one effect that failed.</param>
    private void ScheduleNextFlush(bool stopped)
    {
        _outboxConsecutiveStops = stopped ? Math.Min(_outboxConsecutiveStops + 1, 16) : 0;
        if (storage.State.PendingOutbox.Count == 0) return;
        if (stopped)
        {
            ScheduleOutboxFlush(_settings.Delivery.RetryDelay(_outboxConsecutiveStops));
            return;
        }
        var now = _settings.Time.GetUtcNow();
        if (FindDeliverable(now, []) is { NextAttemptAtUtc: null })
        {
            ScheduleOutboxFlush(TimeSpan.Zero);
            return;
        }
        // A dead tool or external output can only be released by an operator. Don't poll its followers every 50 ms.
        var due = storage.State.PendingOutbox.Where(i => (!i.TurnCallsTool || storage.State.HeldToolItemId is null)
                && !ExternalBlocked(i) && !HeldReminderConflict(i))
            .Min(i => i.NextAttemptAtUtc);
        if (due is null && (storage.State.HeldToolItemId is not null
            || storage.State.PendingOutbox.Any(i => ExternalBlocked(i) || HeldReminderConflict(i)))) return;
        var wait = due - now ?? TimeSpan.Zero;
        ScheduleOutboxFlush(wait > MinRetryWait ? wait : MinRetryWait);
    }

    private static readonly TimeSpan MinRetryWait = TimeSpan.FromMilliseconds(50);

    /// <summary>Whether a receiver was at its `[delivery.targets]` limit: another grain, or an agent that this silo's engine runs.</summary>
    private static bool IsDeferral(Exception ex) => ex is ActorBusyException or DeliveryDeferredException;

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
        try { return await FlushAsync(); }
        catch (EffectFailedException ex)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException!);
            throw;
        }
    }

    /// <exception cref="EffectFailedException">An effect failed. That is recorded already.</exception>
    private async Task<int> FlushAsync()
    {
        ThrowIfRejected();
        // On [Reentrant] grains or [AlwaysInterleave] flush calls, concurrent callers await the in-flight flush
        // rather than returning 0 early while their own committed outbox items are still queued.
        while (_activeFlushTask is { } running)
            await running;

        var task = DrainPendingOutboxCoreAsync();
        _activeFlushTask = task;
        var stopped = false;
        try { return await task; }
        catch (Exception ex)
        {
            stopped = ex is not (OutboxWaitingException or EffectFailedException);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_activeFlushTask, task))
                _activeFlushTask = null;
            ScheduleNextFlush(stopped);
        }
    }

    /// <summary>Carries the first failure of a drain past the effects of other turns.</summary>
    private sealed class EffectFailedException(Exception error) : Exception(error.Message, error);

    private static bool IsReminder(PendingOutboxItemDto item) => item.Kind is "schedule_reminder" or "cancel_reminder";

    private static bool IsExternal(PendingOutboxItemDto item) => item.Kind == "emit" && item.TargetOrTool == "External";

    private static string TurnOf(PendingOutboxItemDto item) => item.TurnEnvelopeId ?? item.ItemId.ToString();

    private bool OrdersExternal(PendingOutboxItemDto item)
    {
        if (!IsExternal(item)) return false;
        var head = storage.State.PendingOutbox.Find(i => TurnOf(i) == TurnOf(item));
        return head is null || ReferenceEquals(head, item) || head.FirstFailedAtUtc is not null;
    }

    private bool HeldReminderConflict(PendingOutboxItemDto item)
    {
        if (!IsReminder(item)) return false;
        return storage.State.DeadOutbox.Any(held =>
            (held.ItemId == storage.State.HeldToolItemId || held.ItemId == storage.State.HeldExternalItemId)
            && storage.State.DeadOutbox.Any(i => IsSameTurn(i, held) && IsReminder(i) && i.TargetOrTool == item.TargetOrTool));
    }

    /// <summary>Tool requeues can move a turn to the front, but never move its external emits ahead of an earlier commit.</summary>
    private bool ExternalBlocked(PendingOutboxItemDto item)
    {
        if (!IsExternal(item)) return false;
        var pending = storage.State.PendingOutbox;
        if (storage.State.HeldExternalItemId is { } heldId && heldId != item.ItemId
            && storage.State.DeadOutbox.Find(i => i.ItemId == heldId) is { } held
            && (held.ExternalOutputOrder == 0 || item.ExternalOutputOrder > 0 && held.ExternalOutputOrder < item.ExternalOutputOrder))
            return true;
        foreach (var earlier in pending.Where(IsExternal))
        {
            if (earlier.ItemId == item.ItemId || !OrdersExternal(earlier)) continue;
            if (earlier.ExternalOutputOrder != item.ExternalOutputOrder)
            {
                if (earlier.ExternalOutputOrder < item.ExternalOutputOrder) return true;
            }
            else if (earlier.ExternalOutputOrder == 0 && pending.IndexOf(earlier) < pending.IndexOf(item))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The first item that may be delivered now. An item that waits for its next attempt holds back the rest of its turn, and
    /// later turns with a tool call if it has one too, so that calls keep their order. The same goes for reminders and
    /// external outputs. Unrelated effects still go on: a webhook that is down for hours must not stop everything else.
    /// </summary>
    /// <param name="tried">Items that this drain tried already.</param>
    private PendingOutboxItemDto? FindDeliverable(DateTimeOffset now, HashSet<Guid> tried)
    {
        var pending = storage.State.PendingOutbox;
        // Block a whole turn if any of its reminder operations would overtake a pending change
        // to the same name. A tool hold can last indefinitely, so unrelated reminders must still run.
        var reminders = pending.Where(IsReminder)
            .ToLookup(TurnOf, i => i.TargetOrTool, StringComparer.Ordinal);
        var held = new HashSet<string>(StringComparer.Ordinal);
        var remindersHeld = new HashSet<string>(StringComparer.Ordinal);
        var toolsHeld = storage.State.HeldToolItemId is not null;
        if (toolsHeld && storage.State.DeadOutbox.Find(i => i.ItemId == storage.State.HeldToolItemId) is { } head)
            remindersHeld.UnionWith(storage.State.DeadOutbox.Where(i => IsReminder(i) && IsSameTurn(i, head)).Select(i => i.TargetOrTool));
        if (storage.State.DeadOutbox.Find(i => i.ItemId == storage.State.HeldExternalItemId) is { } external)
            remindersHeld.UnionWith(storage.State.DeadOutbox.Where(i => IsReminder(i) && IsSameTurn(i, external)).Select(i => i.TargetOrTool));
        foreach (var item in pending)
        {
            var turn = TurnOf(item);
            if (!held.Add(turn)) continue;
            var names = reminders[turn];
            if (!(item.TurnCallsTool && toolsHeld) && !remindersHeld.Overlaps(names)
                && !ExternalBlocked(item) && !HeldReminderConflict(item) && !(item.NextAttemptAtUtc > now) && !tried.Contains(item.ItemId))
                return item;
            toolsHeld |= item.TurnCallsTool;
            remindersHeld.UnionWith(names);
        }
        return null;
    }

    private async Task<int> DrainPendingOutboxCoreAsync()
    {
        var (actorName, entityKey, _) = ResolveIdentity();
        var flushed = 0;
        var tried = new HashSet<Guid>();
        Exception? failure = null;
        while (true)
        {
            PendingOutboxItemDto? next;
            await _stateLock.WaitAsync();
            try
            {
                if (storage.State.PendingOutbox.Count == 0)
                {
                    await StopOutboxReminderAsync();
                    return failure is null ? flushed : throw new EffectFailedException(failure);
                }
                await EnsureOutboxReminderAsync();
                next = FindDeliverable(_settings.Time.GetUtcNow(), tried);
            }
            finally { _stateLock.Release(); }
            if (next is null)
            {
                if (failure is not null) throw new EffectFailedException(failure);
                if (storage.State.HeldToolItemId is { } id && storage.State.PendingOutbox.Exists(i => i.TurnCallsTool))
                    throw new OutboxWaitingException($"{actorName}[{entityKey}] tool turns wait for dead item {id} to be requeued or released.");
                if (storage.State.HeldExternalItemId is { } output && storage.State.PendingOutbox.Exists(ExternalBlocked))
                    throw new OutboxWaitingException($"{actorName}[{entityKey}] external outputs wait for dead item {output} to be requeued or released.");
                var waiting = storage.State.PendingOutbox.Find(item => item.NextAttemptAtUtc is not null);
                throw new OutboxWaitingException(
                    $"{actorName}[{entityKey}] has {storage.State.PendingOutbox.Count} effects that wait until {Time(waiting?.NextAttemptAtUtc)}: {waiting?.LastError}");
            }

            if (_unparked.ContainsKey(next.ItemId))
            {
                await ParkAgainAsync(next.ItemId);
                continue;
            }
            // Overrides that don't fit the bundle must not use up a released message's attempts.
            if (next.Kind == "stash_replay") _ = ActiveKernel;
            try
            {
                using var slot = await _settings.Delivery.AcquireDeliverySlotAsync(next.IsRetry, CancellationToken.None);
                // It may have been removed or changed while it waited for the slot.
                if (!storage.State.PendingOutbox.Any(item => ReferenceEquals(item, next))) continue;
                _delivering = next;
                tried.Add(next.ItemId);
                await DeliverItemAsync(actorName, entityKey, next);
                await RemoveDeliveredAsync(entityKey, next);
                flushed++;
            }
            catch (Exception ex) when (IsDeferral(ex))
            {
                next.Deferrals++;
                _settings.Delivery.RecordDeferred($"target_concurrency:{(next.Kind == "stash_replay" ? actorName : next.TargetOrTool)}");
                throw;
            }
            catch (Exception ex)
            {
                var kind = ex is UnknownEmitTargetException or ToolBudgetExceededException || IsRevoked(actorName, next)
                    ? DeliveryFailureKind.Permanent : effectHost.KindOf(ex);
                if (!await RecordFailureAsync(next, ex, kind)) failure ??= ex;
            }
            finally { _delivering = null; }
        }
    }

    private async Task DeliverItemAsync(string actorName, string entityKey, PendingOutboxItemDto next)
    {
        _settings.CheckRetryWindow(next);
        if (next.Kind == "stash_replay")
        {
            await CommitEnvelopeCoreAsync(next.ReplayEnvelope
                ?? throw new InvalidOperationException("Missing stashed envelope in Orleans outbox."), next);
        }
        else if (next.Kind == "schedule_reminder")
        {
            // A persisted item can predate deployment validation.
            OrleansActorSettings.CheckDuration(actorName, next.TargetOrTool, "after", next.OpOrMsgType);
            if (!string.IsNullOrWhiteSpace(next.IdempotencyKey))
                OrleansActorSettings.CheckDuration(actorName, next.TargetOrTool, "every", next.IdempotencyKey);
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
                dueTime: due,
                period: period);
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
            if (IsRevoked(actorName, next))
                throw new MemoryAccessDeniedException(
                    $"OrgFabric Memory ACL Deny: Principal '{actorName}' lacks access for '{next.Kind}' on memory '{next.TargetOrTool}'.");
            await effectHost.DispatchOutboxItemAsync(CorrelationOf(next, entityKey), actorName, entityKey, next);
            if (next.Kind == "assign_role_task") await StartRoleSlaAsync(next);
        }
    }

    private static string CorrelationOf(PendingOutboxItemDto item, string entityKey) => string.IsNullOrEmpty(item.CorrelationId) ? entityKey : item.CorrelationId;

    private async Task RemoveDeliveredAsync(string entityKey, PendingOutboxItemDto item)
    {
        await _stateLock.WaitAsync();
        try
        {
            // A replayed message leaves the outbox in the write of its own turn.
            if (!storage.State.PendingOutbox.Any(candidate => ReferenceEquals(candidate, item))) return;
            var before = CloneRecord(storage.State);
            // Persist the correlation with the delivery acknowledgement. Keep the native
            // reminder name stable for cancellation, rescheduling and existing deployments.
            if (item.Kind == "schedule_reminder")
                (storage.State.ReminderCorrelations ??= new(StringComparer.Ordinal))[item.TargetOrTool] = CorrelationOf(item, entityKey);
            else if (item.Kind == "cancel_reminder")
                storage.State.ReminderCorrelations?.Remove(item.TargetOrTool);
            if (item.Kind == "escalate")
                storage.State.Escalations.Add($"{item.TargetOrTool}:{entityKey}:{item.OpOrMsgType}");
            storage.State.PendingOutbox.Remove(item);
            await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }
    }

    /// <summary>
    /// Whether this grain's bundle no longer grants a memory effect. The host checks the silo's bundle, but
    /// <see cref="MigrateStateAsync"/> moves one grain at a time. A denial by the host alone is retried, because during a
    /// rolling deploy another silo may have the bundle that grants it.
    /// </summary>
    private bool IsRevoked(string actorName, PendingOutboxItemDto item)
    {
        var mode = item.Kind switch { "append_memory" => "append", "curate_memory" => "curate", _ => null };
        if (mode is null) return false;
        var spec = _activeBundle.Spec;
        var groups = spec.Actors.First(a => a.Name == actorName).MemoryGroups.Select(g => new MemoryGroupBinding(g, null));
        return !new MemoryGrants(spec).Allow(actorName, groups, item.TargetOrTool, mode);
    }

    /// <summary>Stores a failed attempt and the time of the next one. True when there is none, so the item is dead now.</summary>
    private async Task<bool> RecordFailureAsync(PendingOutboxItemDto item, Exception error, DeliveryFailureKind kind)
    {
        await _stateLock.WaitAsync();
        try
        {
            var index = storage.State.PendingOutbox.FindIndex(candidate => ReferenceEquals(candidate, item));
            if (index < 0) return true;
            var now = _settings.Time.GetUtcNow();
            var failed = CloneOutboxItem(item);
            failed.Attempts++;
            if (kind == DeliveryFailureKind.Limited) failed.LimitedAttempts++;
            failed.LastError = error.Message;
            failed.NextAttemptAtUtc = _settings.OutboxRetry.NextAttempt(kind, failed.Attempts, failed.LimitedAttempts, item.FirstFailedAtUtc, now);
            failed.FirstFailedAtUtc ??= now;
            var (actorName, entityKey) = ParseKey();
            OrgTelemetry.OrleansFlushFailures.Add(1,
                new KeyValuePair<string, object?>("org.name", _activeBundle.Spec.Name),
                new KeyValuePair<string, object?>("org.actor", actorName),
                new KeyValuePair<string, object?>("effect.kind", failed.Kind));
            // If the write fails, the memory of this activation still keeps the wait and the age of the call.
            storage.State.PendingOutbox[index] = failed;
            if (failed.NextAttemptAtUtc is null)
            {
                _unparked[failed.ItemId] = (failed, error.GetType().Name, kind == DeliveryFailureKind.Permanent);
                await ParkAsync(index, failed, error.GetType().Name, kind == DeliveryFailureKind.Permanent);
                return true;
            }
            try { await storage.WriteStateAsync(); }
            finally { ReportWaiting(actorName, entityKey, failed, error.GetType().Name); }
            return false;
        }
        finally { _stateLock.Release(); }
    }

    private async Task ParkAgainAsync(Guid itemId)
    {
        await _stateLock.WaitAsync();
        try
        {
            // An operator may have changed the item meanwhile.
            if (!_unparked.TryGetValue(itemId, out var given)) return;
            var index = storage.State.PendingOutbox.FindIndex(item => item.ItemId == itemId);
            if (index < 0) _unparked.Remove(itemId);
            else await ParkAsync(index, given.Failed, given.ErrorType, given.Permanent);
        }
        finally { _stateLock.Release(); }
    }

    private void ReportWaiting(string actorName, string entityKey, PendingOutboxItemDto failed, string errorType)
    {
        var (about, next) = ($"batch={failed.TurnEnvelopeId} item={failed.ItemId}", Time(failed.NextAttemptAtUtc));
        effectHost.OnOutboxEvent(actorName, entityKey, failed, "OUTBOX_BATCH_RETRY_FAILED",
            $"{about} attempts={failed.Attempts} next={next} error={failed.LastError}", errorType);
        if (!OutboxRetryPolicy.WarnsAfter(failed.Attempts)) return;
        if (!OutboxRetryPolicy.IsLate(failed.Attempts - 1))
            OrgTelemetry.DeliveryBatchLate.Add(1,
                new KeyValuePair<string, object?>("org.name", _activeBundle.Spec.Name),
                new KeyValuePair<string, object?>("org.actor", actorName));
        var (since, end) = (Time(failed.FirstFailedAtUtc), Time(failed.FirstFailedAtUtc + _settings.OutboxRetry.Window));
        effectHost.OnOutboxEvent(actorName, entityKey, failed, "OUTBOX_BATCH_RETRYING",
            $"{about} failing since {since}, attempts={failed.Attempts}, next={next}, gives up by {end} error={failed.LastError}", errorType);
        _logger?.LogWarning(
            "Outbox item {ItemId} ({Kind} {Target}) of {Actor}[{EntityKey}] is not delivered yet: failing since {Since}, {Attempts} attempts, next at {Next}, gives up by {End} (correlationId={CorrelationId}): {Error}",
            failed.ItemId, failed.Kind, failed.TargetOrTool, actorName, entityKey, since, failed.Attempts, next, end, failed.CorrelationId, failed.LastError);
    }

    private static string Time(DateTimeOffset? time) => time?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? "never";

    /// <summary>Moves an item and the rest of its turn to the dead ones. The caller holds the state lock. Returns how many moved.</summary>
    private async Task<int> ParkAsync(int index, PendingOutboxItemDto failed, string errorType, bool permanent)
    {
        var before = CloneRecord(storage.State);
        // The native operation might already have succeeded. An empty value suppresses
        // ambiguous ticks until an acknowledged reschedule or cancellation replaces it.
        // Missing values remain valid for legacy registrations.
        if (failed.Kind is "schedule_reminder" or "cancel_reminder")
            (storage.State.ReminderCorrelations ??= new(StringComparer.Ordinal))[failed.TargetOrTool] = "";
        storage.State.PendingOutbox.RemoveAt(index);
        storage.State.DeadOutbox.Add(failed);
        // Persist the hold with the failed turn so later tool calls cannot pass it after restart.
        if (failed.TurnCallsTool)
            storage.State.HeldToolItemId = failed.ItemId;
        if (IsExternal(failed))
            storage.State.HeldExternalItemId = failed.ItemId;
        // The rest of the turn may depend on the failed effect. Other turns go on.
        var rest = storage.State.PendingOutbox.Skip(index).Where(item => IsSameTurn(item, failed)).ToList();
        foreach (var later in rest)
        {
            var stopped = CloneOutboxItem(later);
            stopped.LastError = $"Not dispatched because an earlier effect of turn '{failed.TurnEnvelopeId}' failed: {failed.Kind} {failed.TargetOrTool}.";
            storage.State.PendingOutbox.Remove(later);
            storage.State.DeadOutbox.Add(stopped);
        }
        await PersistStateOrRestoreAsync(before);
        _unparked.Remove(failed.ItemId);

        var (actorName, entityKey) = ParseKey();
        OrgTelemetry.DeliveryBatchDeadLettered.Add(1,
            new KeyValuePair<string, object?>("org.name", _activeBundle.Spec.Name),
            new KeyValuePair<string, object?>("org.actor", actorName),
            new KeyValuePair<string, object?>("org.permanent", permanent));
        effectHost.OnOutboxEvent(actorName, entityKey, failed, "OUTBOX_BATCH_DEAD",
            $"batch={failed.TurnEnvelopeId} item={failed.ItemId} attempts={failed.Attempts} error={failed.LastError}", errorType);
        _logger?.LogError(
            "Dead-lettered Orleans outbox item {ItemId} for {Actor}[{EntityKey}] after {Attempts} attempts, with {Skipped} later effects of its turn (correlationId={CorrelationId}): {Error}",
            failed.ItemId, actorName, entityKey, failed.Attempts, rest.Count, failed.CorrelationId, failed.LastError);
        if (storage.State.PendingOutbox.Count == 0)
            await StopOutboxReminderAsync();
        return rest.Count + 1;
    }

    private static bool IsSameTurn(PendingOutboxItemDto item, PendingOutboxItemDto other)
        => ReferenceEquals(item, other) || (item.TurnEnvelopeId is not null && item.TurnEnvelopeId == other.TurnEnvelopeId);

    /// <summary>The item without its failures, except how old the call is, unless somebody confirmed that repeating it is safe.</summary>
    private static PendingOutboxItemDto Requeued(PendingOutboxItemDto item, bool confirmed)
    {
        var again = CloneOutboxItem(item);
        (again.Attempts, again.LimitedAttempts, again.Deferrals, again.LastError, again.NextAttemptAtUtc) = (0, 0, 0, null, null);
        if (confirmed) again.FirstFailedAtUtc = null;
        return again;
    }

    public async Task<OutboxItemResult> RequeueDeadOutboxAsync(Guid itemId, bool confirmed = false)
    {
        List<PendingOutboxItemDto> turn;
        await _stateLock.WaitAsync();
        try
        {
            if (storage.State.DeadOutbox.Find(item => item.ItemId == itemId) is not { } requested)
                return new(storage.State.PendingOutbox.Any(item => item.ItemId == itemId) ? OutboxItemChange.WrongStatus : OutboxItemChange.NotFound);
            // Dead items keep the order of their turn, starting with the one that failed. Delivered effects are no longer stored.
            turn = storage.State.DeadOutbox.Where(item => IsSameTurn(item, requested)).ToList();
            if (!confirmed && turn.Any(_settings.NeedsConfirmation)) return new(OutboxItemChange.NeedsConfirmation);
            await EnsureOutboxReminderAsync();
            var before = CloneRecord(storage.State);
            var index = storage.State.PendingOutbox.Count;
            if (storage.State.HeldToolItemId == turn[0].ItemId)
            {
                storage.State.HeldToolItemId = null;
                // A pending non-tool turn may also be waiting on a reminder in this turn.
                index = 0;
            }
            if (storage.State.HeldExternalItemId == turn[0].ItemId)
            {
                storage.State.HeldExternalItemId = null;
                index = 0;
            }
            var requeued = turn.Select(item => Requeued(item, confirmed)).ToList();
            if (index == storage.State.PendingOutbox.Count)
                foreach (var item in requeued.Where(IsExternal))
                    item.ExternalOutputOrder = ++storage.State.ExternalOutputOrder;
            foreach (var item in turn) storage.State.DeadOutbox.Remove(item);
            storage.State.PendingOutbox.InsertRange(index, requeued);
            await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }
        ReportRequeued(turn[0], turn.Count, confirmed);
        return new(OutboxItemChange.Done, turn.Count);
    }

    public async Task<OutboxItemResult> ReleaseDeadToolHoldAsync(Guid itemId)
    {
        await _stateLock.WaitAsync();
        try
        {
            if (storage.State.HeldToolItemId != itemId && storage.State.HeldExternalItemId != itemId)
                return new(storage.State.DeadOutbox.Any(i => i.ItemId == itemId) || storage.State.PendingOutbox.Any(i => i.ItemId == itemId)
                    ? OutboxItemChange.WrongStatus : OutboxItemChange.NotFound);
            var before = CloneRecord(storage.State);
            if (storage.State.HeldToolItemId == itemId) storage.State.HeldToolItemId = null;
            if (storage.State.HeldExternalItemId == itemId) storage.State.HeldExternalItemId = null;
            await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }
        _logger?.LogWarning("Released outbox order hold for dead item {ItemId} in grain {GrainId}", itemId, this.GetGrainId());
        ScheduleOutboxFlush(TimeSpan.Zero);
        return new(OutboxItemChange.Done, 1);
    }

    public async Task<OutboxItemResult> RetryOutboxItemNowAsync(Guid itemId)
    {
        PendingOutboxItemDto item;
        await _stateLock.WaitAsync();
        try
        {
            if (FindRetrying(itemId, out var index) is { } refused) return refused;
            item = storage.State.PendingOutbox[index];
            if (_settings.NeedsConfirmation(item)) return new(OutboxItemChange.NeedsConfirmation);
            var before = CloneRecord(storage.State);
            storage.State.PendingOutbox[index] = Requeued(item, confirmed: false);
            await PersistStateOrRestoreAsync(before);
            _unparked.Remove(itemId);
        }
        finally { _stateLock.Release(); }
        ReportRequeued(item, 1, confirmed: false);
        return new(OutboxItemChange.Done, 1);
    }

    // Stopping a requeued tool turn would put it ahead of any pending turn it currently waits for.
    private bool CanHoldToolTurn(int index)
    {
        var pending = storage.State.PendingOutbox;
        if (storage.State.HeldToolItemId is not null || pending.FindIndex(i => i.TurnCallsTool) != index) return false;
        return !HasEarlierReminderConflict(index);
    }

    private bool HasEarlierReminderConflict(int index)
    {
        var pending = storage.State.PendingOutbox;
        var names = pending.Skip(index).Where(i => IsSameTurn(i, pending[index]) && IsReminder(i))
            .Select(i => i.TargetOrTool).ToHashSet(StringComparer.Ordinal);
        return pending.Take(index).Any(i => IsReminder(i) && names.Contains(i.TargetOrTool));
    }

    public async Task<OutboxItemResult> StopRetryingOutboxItemAsync(Guid itemId)
    {
        await _stateLock.WaitAsync();
        try
        {
            if (FindRetrying(itemId, out var index) is { } refused) return refused;
            if (storage.State.PendingOutbox[index].TurnCallsTool && !CanHoldToolTurn(index))
                return new(OutboxItemChange.WrongStatus);
            if (IsExternal(storage.State.PendingOutbox[index])
                && (ExternalBlocked(storage.State.PendingOutbox[index]) || HasEarlierReminderConflict(index)))
                return new(OutboxItemChange.WrongStatus);
            var stopped = CloneOutboxItem(storage.State.PendingOutbox[index]);
            stopped.LastError = $"Stopped by an operator. Last error: {stopped.LastError}";
            stopped.NextAttemptAtUtc = null;
            return new(OutboxItemChange.Done, await ParkAsync(index, stopped, "StoppedByOperator", permanent: false));
        }
        finally
        {
            _stateLock.Release();
            // Other turns may have waited for it.
            ScheduleOutboxFlush(TimeSpan.Zero);
        }
    }

    /// <summary>The caller holds the state lock. Returns why the item can't be changed, or null and its index.</summary>
    private OutboxItemResult? FindRetrying(Guid itemId, out int index)
    {
        index = storage.State.PendingOutbox.FindIndex(item => item.ItemId == itemId);
        if (index < 0)
            return new(storage.State.DeadOutbox.Any(item => item.ItemId == itemId) ? OutboxItemChange.WrongStatus : OutboxItemChange.NotFound);
        var item = storage.State.PendingOutbox[index];
        if (item.FirstFailedAtUtc is null) return new(OutboxItemChange.WrongStatus);
        return ReferenceEquals(item, _delivering) ? new(OutboxItemChange.Delivering) : null;
    }

    private void ReportRequeued(PendingOutboxItemDto first, int count, bool confirmed)
    {
        var (actorName, entityKey) = ParseKey();
        effectHost.OnOutboxEvent(actorName, entityKey, first, "OUTBOX_BATCH_REQUEUED",
            $"batch={first.TurnEnvelopeId} item={first.ItemId}{(confirmed ? " confirmed=true" : "")}", errorType: null);
        _logger?.LogInformation("Requeued {Count} outbox items of turn {TurnEnvelopeId} for {Actor}[{EntityKey}]",
            count, first.TurnEnvelopeId, actorName, entityKey);
        ScheduleOutboxFlush(TimeSpan.Zero);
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

        // The reminder stays registered, so its next tick after the migration runs.
        ThrowIfRejected();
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

            var outcome = await ReceiveEnvelopeAsync(new OrleansEnvelopeDto
            {
                EnvelopeId = tickId,
                CorrelationId = string.IsNullOrWhiteSpace(corrId) ? entityKey : corrId,
                Sender = OrgStepKernel.ReminderSender,
                Target = actorName,
                MsgType = OrgStepKernel.ReminderMsgType(rName),
                PayloadJson = payloadJson
            });

            if (oneShot && outcome != "ReminderDeferred")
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
        var scheduleId = Guid.NewGuid();
        long tick = 0;
        var timer = this.RegisterGrainTimer(
            async ct =>
            {
                if (st.EveryDuration is null)
                    CancelOrleansTimer(st.TimerName);
                var payloadJson = new Dictionary<string, string>(StringComparer.Ordinal);
                if (decl.KeyBy is not null)
                    payloadJson[decl.KeyBy.Name] = System.Text.Json.JsonSerializer.Serialize(entityKey);
                await ReceiveEnvelopeAsync(new OrleansEnvelopeDto
                {
                    EnvelopeId = $"tmr_{st.TimerName}_{scheduleId:N}_{++tick}",
                    CorrelationId = corrId,
                    Sender = OrgStepKernel.TimerSender,
                    Target = actorName,
                    MsgType = OrgStepKernel.TimerMsgType(st.TimerName),
                    PayloadJson = payloadJson
                });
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
        // The reminder stays, in case the response is refused.
        if (storage.State.ResolvedRoleTaskGates.GetValueOrDefault(reminderName) == ResponseHeld) return;

        // Mutual exclusion with role_task response & idempotency across duplicate reminder ticks / silo failover
        if (storage.State.ResolvedRoleTaskGates.ContainsKey(reminderName))
        {
            var stale = await reminderRegistry.GetReminder(this.GetGrainId(), reminderName);
            if (stale is not null)
                await reminderRegistry.UnregisterReminder(this.GetGrainId(), stale);
            return;
        }

        // Before the gate is stored as timed out: a later tick skips it, so the timeout handler must be able to run now.
        _ = ActiveKernel;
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
        // Stashes are queued data. Validate at replay dispatch, not during the releasing turn.
        var stashed = storage.State.StashedEnvelopes.Select(d => new OrgEnvelope(
            d.EnvelopeId, d.CorrelationId, d.Sender, d.Target, d.MsgType,
            OrleansWire.Decode(d.PayloadJson),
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
        item.HopCount = source.HopCount;
        item.TurnEnvelopeId = source.EnvelopeId;
        item.ItemId = Guid.NewGuid();
        return item;
    }

    internal static PendingOutboxItemDto ToOutboxDto(
        OutboxEffect eff, string orgName, string actorName, string key, OrleansEnvelopeDto source, int ordinal, ActorInstanceState state) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => new PendingOutboxItemDto
        {
            Kind = "irreversible_tool",
            IdempotencyKey = irr.IdempotencyKey,
            TargetOrTool = irr.ToolName,
            OpOrMsgType = irr.OpName,
            ArgsJson = SerializeFields(irr.NamedArgs.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal)),
            CorrelationId = source.CorrelationId
        },
        EmitMessageOutbox em => new PendingOutboxItemDto
        {
            Kind = "emit",
            IdempotencyKey = ActorStateCodec.EmitEnvelopeId(orgName, actorName, key, source.EnvelopeId, ordinal),
            TargetOrTool = em.Target,
            OpOrMsgType = em.MsgType,
            ArgsJson = SerializeFields(em.Payload),
            CorrelationId = source.CorrelationId
        },
        RoleTaskOutbox rt => new PendingOutboxItemDto
        {
            Kind = "assign_role_task",
            IdempotencyKey = $"roletask:{source.EnvelopeId}:{ordinal}",
            TargetOrTool = rt.RoleName,
            OpOrMsgType = $"{rt.TaskName}|{rt.BoundHash}",
            ArgsJson = SerializeFields(rt.ContextArgs.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal)),
            ActorStateJson = SerializeFields(state.Fields),
            CorrelationId = source.CorrelationId
        },
        AppendMemoryOutbox am => new PendingOutboxItemDto
        {
            Kind = "append_memory",
            TargetOrTool = am.MemoryName,
            OpOrMsgType = am.Entry,
            CorrelationId = source.CorrelationId
        },
        CurateMemoryOutbox cm => new PendingOutboxItemDto
        {
            Kind = "curate_memory",
            TargetOrTool = cm.MemoryName,
            OpOrMsgType = cm.Entry,
            CorrelationId = source.CorrelationId
        },
        EscalateOutbox esc => new PendingOutboxItemDto
        {
            Kind = "escalate",
            TargetOrTool = esc.RoleName,
            OpOrMsgType = esc.Reason,
            CorrelationId = source.CorrelationId
        },
        ScheduleReminderOutbox sr => new PendingOutboxItemDto
        {
            Kind = "schedule_reminder",
            IdempotencyKey = sr.EveryDuration ?? "",
            TargetOrTool = sr.ReminderName,
            OpOrMsgType = sr.AfterDuration,
            CorrelationId = source.CorrelationId
        },
        CancelReminderOutbox cr => new PendingOutboxItemDto
        {
            Kind = "cancel_reminder",
            TargetOrTool = cr.ReminderName,
            OpOrMsgType = "",
            CorrelationId = source.CorrelationId
        },
        _ => throw new NotSupportedException(eff.GetType().Name)
    };
}

/// <summary>
/// Standard single-threaded Plane 1 Microsoft Orleans Virtual Grain (`actor`).
/// Key format: "{ActorName}::{EntityKey}".
/// </summary>
[RequiresActorSettings]
public sealed class OrgActorGrain(
    OrleansActorSettings settings,
    IOrleansEffectHost effectHost,
    IReminderRegistry reminderRegistry,
    [PersistentState("orgActor", "AutoOrgStore")] IPersistentState<OrleansActorRecord> storage,
    ILogger<OrgActorGrainBase>? logger = null)
    : OrgActorGrainBase(settings, effectHost, reminderRegistry, storage, logger)
{
}

/// <summary>
/// Reentrant Plane 1 Microsoft Orleans Virtual Grain (`reentrant actor`), interleaving turns across external awaits.
/// Key format: "{ActorName}::{EntityKey}".
/// </summary>
[Reentrant, RequiresActorSettings]
public sealed class OrgReentrantActorGrain(
    OrleansActorSettings settings,
    IOrleansEffectHost effectHost,
    IReminderRegistry reminderRegistry,
    [PersistentState("orgActor", "AutoOrgStore")] IPersistentState<OrleansActorRecord> storage,
    ILogger<OrgActorGrainBase>? logger = null)
    : OrgActorGrainBase(settings, effectHost, reminderRegistry, storage, logger), IOrgReentrantActorGrain
{
}

/// <summary>
/// Stateless worker grain (`stateless actor`): zero persistence, automatic silo-local horizontal parallelism.
/// Key format: "{ActorName}".
/// </summary>
[StatelessWorker, RequiresActorSettings]
public sealed class OrgStatelessWorkerGrain(
    OrleansActorSettings settings,
    IOrleansEffectHost effectHost)
    : Grain, IOrgStatelessWorkerGrain
{
    private readonly OrgSpec _spec = settings.Bundle.Spec;
    private readonly OrgStepKernel _kernel = settings.Kernel;

    public async Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto dto)
    {
        try { return await RunAsync(dto); }
        catch (Exception ex) when (ex is not (ActorBusyException or DeliveryDeferredException))
        {
            // The sender can be on another silo, where the exception has lost some of what tells whether it can pass.
            DeliveryFailures.MarkKind(ex, effectHost.KindOf(ex));
            throw;
        }
    }

    private async Task<string> RunAsync(OrleansEnvelopeDto dto)
    {
        var actorName = this.GetPrimaryKeyString();
        var decl = _spec.Actors.First(a => a.Name == actorName);
        var emptyState = ActorInstanceState.CreateInitial(decl);
        var env = new OrgEnvelope(
            dto.EnvelopeId, dto.CorrelationId, dto.Sender, dto.Target, dto.MsgType,
            OrleansWire.DecodePayload(_spec, dto.MsgType, dto.PayloadJson));

        StepOutcome step;
        TimeSpan elapsed;
        // Held for the handler only. Its effects can reach another actor with a limit, or this one again.
        using (await settings.AcquireTurnAsync(actorName, dto.FromOutbox, dto.IsRetry))
        {
            var started = Stopwatch.GetTimestamp();
            var session = _kernel.BeginTurn(decl, OrgStepKernel.StatelessKey, emptyState, env);
            var effectResults = new List<object?>();
            step = session.Advance();
            while (step is NeedPreCommitEffect need)
            {
                var val = await effectHost.ExecutePreCommitAsync(dto.CorrelationId, actorName, OrgStepKernel.StatelessKey, need.Effect);
                effectResults.Add(val);
                step = session.Resume(need.ContinuationId, val);
            }
            elapsed = Stopwatch.GetElapsedTime(started);
            effectHost.OnTurnDecided(new OrleansTurn(
                env, actorName, OrgStepKernel.StatelessKey, settings.Bundle.LawSha256, emptyState, effectResults, [], step) { Elapsed = elapsed });
        }

        if (step is Committed turn)
            await DispatchEffectsAsync(turn, dto, actorName);
        await effectHost.OnTurnExecutedAsync(env, actorName, OrgStepKernel.StatelessKey, step, elapsed);
        switch (step)
        {
            case GuardBlocked:
                return "GuardBlocked";
            case ContractViolation cv:
                throw new OrgSecurityViolationException($"{cv.Code}: {cv.Detail}");
            case Committed:
                return "Committed";
            default:
                return step.GetType().Name;
        }
    }

    private async Task DispatchEffectsAsync(Committed turn, OrleansEnvelopeDto dto, string actorName)
    {
        int ordinal = 0;
        foreach (var eff in turn.Outbox)
        {
            if (eff is ScheduleTimerOutbox or CancelTimerOutbox or ScheduleReminderOutbox or CancelReminderOutbox)
                continue;
            var item = OrgActorGrainBase.ToOutboxDto(eff, _spec.Name, actorName, OrgStepKernel.StatelessKey, dto, ordinal++, turn.NewState);
            item.InboxRootEnvelopeId = dto.InboxRootEnvelopeId;
            item.HopCount = dto.HopCount;
            item.FirstFailedAtUtc = dto.FirstFailedAtUtc;
            settings.CheckRetryWindow(item);
            await effectHost.DispatchOutboxItemAsync(dto.CorrelationId, actorName, OrgStepKernel.StatelessKey, item);
        }
    }
}
