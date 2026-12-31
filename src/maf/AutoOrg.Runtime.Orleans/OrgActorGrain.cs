using System.Diagnostics;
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
    /// <summary>
    /// Queues a dead-lettered effect again, with the later effects of its turn that were not dispatched because of it. They keep
    /// their order and idempotency keys, and follow what the grain already has queued. Pass the item ID of any of them.
    /// Returns how many were queued: 0 when there is no such dead item.
    /// </summary>
    Task<int> RequeueDeadOutboxAsync(Guid itemId);
    /// <summary>
    /// Delivers the grain's outbox and returns how many items were delivered. Throws when a failure or a busy receiver stopped it
    /// until its retry. A dead-lettered turn doesn't stop it: look for those in <see cref="OrleansActorRecord.DeadOutbox"/>.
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
    ActorInstanceState StateBefore, IReadOnlyList<object?> EffectResults, IReadOnlyList<ActorInstanceState> RebasedStates, StepOutcome Outcome);

public interface IOrleansEffectHost
{
    Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, string entityKey, PreCommitEffect effect, CancellationToken ct = default);
    Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default);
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
    private const int OutboxMaxAttempts = 8;
    /// <summary>The gate's response arrived while the grain was stopped and will be delivered again, so the gate can't time out yet.</summary>
    private const string ResponseHeld = "RESPONSE_HELD";

    private readonly OrleansActorSettings _settings = settings;
    private OrgBundle _activeBundle = settings.Bundle;
    /// <summary>The stored bundle, when the host doesn't accept it. <see cref="_activeBundle"/> doesn't apply to this grain then.</summary>
    private BundleAdmission? _rejected;
    private OrgStepKernel? _kernel = settings.Kernel;
    private readonly ILogger<OrgActorGrainBase>? _logger = logger;
    private readonly Dictionary<string, IGrainTimer> _grainTimers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private IGrainTimer? _outboxFlushTimer;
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

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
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
        ItemId = item.ItemId,
        ReplayEnvelope = item.ReplayEnvelope,
        ActorStateJson = item.ActorStateJson,
        HopCount = item.HopCount,
        Deferrals = item.Deferrals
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
        catch (Exception ex) when (ex is OrgSecurityViolationException or OrgAclDeniedException or OrgValueTypeException)
        {
            // Delivering the response again can't succeed. After any other failure it can, so the gate stays held.
            await ReleaseHeldGateAsync(dto);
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
                effectHost.OnTurnDecided(new OrleansTurn(env, actorName, entityKey, lawSha256, stateBefore, effectResults, rebasedStates, step));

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
                            unstashed = committed.UnstashedToReplay.Select(ToEnvelopeDto).ToList();
                            foreach (var envelope in unstashed) envelope.HopCount = dto.HopCount;

                            // Register durable wake-up BEFORE persisting pending outbox items so a crash between
                            // WriteStateAsync and reminder registration can never strand durable work.
                            hasPendingOutbox = newOutboxItems.Count > 0 || unstashed.Count > 0;
                            if (hasPendingOutbox)
                                await EnsureOutboxReminderAsync();

                            // Phase 2A: Persist NewState + ProcessedEnvelopeId + PendingOutbox ATOMICALLY BEFORE external side effects!
                            var before = CloneRecord(storage.State);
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
                                    ReplayEnvelope = envelope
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
            await FlushPendingOutboxAsync();
        }
        catch (Exception ex) when (IsDeferral(ex))
        {
            _logger?.LogDebug("Outbox flush of grain {GrainId} is deferred: {Reason}", this.GetGrainId(), ex.Message);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Background outbox flush failed for grain {GrainId}; items that are still pending will be retried", this.GetGrainId());
        }
    }

    private void ScheduleOutboxRetry()
    {
        _outboxConsecutiveFailures = Math.Min(_outboxConsecutiveFailures + 1, 16);
        ScheduleOutboxFlush(_settings.Delivery.RetryDelay(_outboxConsecutiveFailures));
    }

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
        ThrowIfRejected();
        // On [Reentrant] grains or [AlwaysInterleave] flush calls, concurrent callers await the in-flight flush
        // rather than returning 0 early while their own committed outbox items are still queued.
        while (_activeFlushTask is { } running)
            await running;

        var task = DrainPendingOutboxCoreAsync();
        _activeFlushTask = task;
        try
        {
            var flushed = await task;
            _outboxConsecutiveFailures = 0;
            return flushed;
        }
        catch
        {
            if (storage.State.PendingOutbox.Count > 0)
                ScheduleOutboxRetry();
            throw;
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

            // Overrides that don't fit the bundle must not use up a released message's attempts.
            if (next.Kind == "stash_replay") _ = ActiveKernel;
            var corr = string.IsNullOrEmpty(next.CorrelationId) ? entityKey : next.CorrelationId;
            try
            {
                using var slot = await _settings.Delivery.AcquireDeliverySlotAsync(next.IsRetry, CancellationToken.None);
                // It may have been removed while it waited for the slot.
                if (!storage.State.PendingOutbox.Any(item => ReferenceEquals(item, next))) continue;
                if (next.Kind == "stash_replay")
                {
                    await CommitEnvelopeCoreAsync(next.ReplayEnvelope
                        ?? throw new InvalidOperationException("Missing stashed envelope in Orleans outbox."), next);
                }
                else if (next.Kind == "schedule_reminder")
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
                    if (IsRevoked(actorName, next))
                        throw new MemoryAccessDeniedException(
                            $"OrgFabric Memory ACL Deny: Principal '{actorName}' lacks access for '{next.Kind}' on memory '{next.TargetOrTool}'.");
                    await effectHost.DispatchOutboxItemAsync(corr, actorName, entityKey, next);
                    if (next.Kind == "assign_role_task") await StartRoleSlaAsync(next);
                }
            }
            catch (Exception ex) when (IsDeferral(ex))
            {
                next.Deferrals++;
                _settings.Delivery.RecordDeferred($"target_concurrency:{(next.Kind == "stash_replay" ? actorName : next.TargetOrTool)}");
                throw;
            }
            catch (Exception ex)
            {
                var permanent = ex is UnknownEmitTargetException or ToolBudgetExceededException || IsRevoked(actorName, next);
                var dead = await RecordOutboxFailureAsync(next, next.ItemId, ex.Message, permanent);
                if (!dead) throw;
                continue;
            }

            await _stateLock.WaitAsync();
            try
            {
                if (storage.State.PendingOutbox.Count > 0 && ReferenceEquals(storage.State.PendingOutbox[0], next))
                {
                    var before = CloneRecord(storage.State);
                    if (next.Kind == "escalate")
                        storage.State.Escalations.Add($"{next.TargetOrTool}:{entityKey}:{next.OpOrMsgType}");
                    storage.State.PendingOutbox.RemoveAt(0);
                    await PersistStateOrRestoreAsync(before);
                }
            }
            finally { _stateLock.Release(); }
            flushed++;
        }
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

    public async Task RecordOutboxDispatchFailureAsync(Guid itemId, string error, bool permanent)
    {
        if (itemId == Guid.Empty) throw new ArgumentException("Outbox item ID is required.", nameof(itemId));
        var dead = await RecordOutboxFailureAsync(null, itemId, error, permanent);
        if (!dead && storage.State.PendingOutbox.Count > 0)
            ScheduleOutboxRetry();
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
            var dead = permanent || failed.Attempts >= OutboxMaxAttempts;
            var skipped = 0;
            var before = CloneRecord(storage.State);
            if (dead)
            {
                storage.State.PendingOutbox.RemoveAt(index);
                storage.State.DeadOutbox.Add(failed);
                // The rest of the turn may depend on the failed effect. Other turns go on.
                foreach (var later in storage.State.PendingOutbox.Skip(index).Where(item => IsSameTurn(item, failed)).ToList())
                {
                    var stopped = CloneOutboxItem(later);
                    stopped.LastError = $"Not dispatched because an earlier effect of turn '{failed.TurnEnvelopeId}' failed: {failed.Kind} {failed.TargetOrTool}.";
                    storage.State.PendingOutbox.Remove(later);
                    storage.State.DeadOutbox.Add(stopped);
                    skipped++;
                }
            }
            else
            {
                storage.State.PendingOutbox[index] = failed;
            }
            await PersistStateOrRestoreAsync(before);
            var (actorName, entityKey) = ParseKey();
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
                    "Dead-lettered Orleans outbox item {ItemId} for {Actor}[{EntityKey}] after {Attempts} attempts, with {Skipped} later effects of its turn (correlationId={CorrelationId}): {Error}",
                    failed.ItemId, actorName, entityKey, failed.Attempts, skipped, failed.CorrelationId, error);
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

    private static bool IsSameTurn(PendingOutboxItemDto item, PendingOutboxItemDto other)
        => ReferenceEquals(item, other) || (item.TurnEnvelopeId is not null && item.TurnEnvelopeId == other.TurnEnvelopeId);

    public async Task<int> RequeueDeadOutboxAsync(Guid itemId)
    {
        if (itemId == Guid.Empty) throw new ArgumentException("Outbox item ID is required.", nameof(itemId));
        List<PendingOutboxItemDto> turn;
        await _stateLock.WaitAsync();
        try
        {
            if (storage.State.DeadOutbox.Find(item => item.ItemId == itemId) is not { } requested) return 0;
            // Dead items keep the order of their turn, starting with the one that failed. Delivered effects are no longer stored.
            turn = storage.State.DeadOutbox.Where(item => IsSameTurn(item, requested)).ToList();
            await EnsureOutboxReminderAsync();
            var before = CloneRecord(storage.State);
            foreach (var item in turn)
            {
                var again = CloneOutboxItem(item);
                (again.Attempts, again.Deferrals, again.LastError) = (0, 0, null);
                storage.State.DeadOutbox.Remove(item);
                storage.State.PendingOutbox.Add(again);
            }
            await PersistStateOrRestoreAsync(before);
        }
        finally { _stateLock.Release(); }
        var (actorName, entityKey) = ParseKey();
        _logger?.LogInformation("Requeued {Count} dead outbox items of turn {TurnEnvelopeId} for {Actor}[{EntityKey}]",
            turn.Count, turn[0].TurnEnvelopeId, actorName, entityKey);
        ScheduleOutboxFlush(TimeSpan.Zero);
        return turn.Count;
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
                env, actorName, OrgStepKernel.StatelessKey, settings.Bundle.LawSha256, emptyState, effectResults, [], step));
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
            await effectHost.DispatchOutboxItemAsync(dto.CorrelationId, actorName, OrgStepKernel.StatelessKey, item);
        }
    }
}
