using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>An inbox admission was refused. Hosts reply with <see cref="StatusCode"/> (400, 409, 429, 503) and, when set, `Retry-After`.</summary>
public sealed class IngressRejectedException(int statusCode, string code, int? retryAfterSeconds, string message) : Exception(message)
{
    public const string IdempotencyConflict = "idempotency_conflict";
    public const string LaneFull = "lane_full";
    public const string ScopeFull = "scope_full";
    public const string Unavailable = "inbox_unavailable";
    public const string ShuttingDown = "shutting_down";
    public const string InvalidPayload = "invalid_payload";

    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>Validated `[ingress]` inbox settings.</summary>
public sealed record IngressInboxOptions(
    bool AsyncByDefault,
    TimeSpan? SyncWait,
    TimeSpan MaxPreferWait,
    bool ReleaseAtHandoff,
    int MaxLaneDepth,
    int MaxDepth,
    int DispatchConcurrency,
    int CascadeConcurrency,
    TimeSpan Lease,
    int MaxAttempts,
    TimeSpan RetryBackoffMin,
    TimeSpan RetryBackoffMax,
    bool BlockLaneOnPoison,
    TimeSpan DedupRetention,
    TimeSpan DeadRetention,
    bool RequireIdempotencyKey,
    IReadOnlyDictionary<string, int> TargetMaxConcurrency,
    bool AcceptWhilePaused = false,
    IReadOnlyDictionary<string, int>? TargetLaneConcurrency = null,
    bool ExactDepth = false)
{
    public IReadOnlyDictionary<string, int> LaneConcurrency => TargetLaneConcurrency ?? EmptyTargets;
    private static readonly IReadOnlyDictionary<string, int> EmptyTargets = new Dictionary<string, int>(StringComparer.Ordinal);

    public static IngressInboxOptions From(IngressBindingEntry? b)
    {
        b ??= new IngressBindingEntry();
        return new IngressInboxOptions(
            AsyncByDefault: b.Mode == "async",
            SyncWait: b.SyncWaitSeconds > 0 ? TimeSpan.FromSeconds(b.SyncWaitSeconds) : null,
            MaxPreferWait: TimeSpan.FromSeconds(b.MaxPreferWaitSeconds),
            ReleaseAtHandoff: b.LaneRelease != "completed",
            MaxLaneDepth: b.MaxLaneDepth,
            MaxDepth: b.MaxDepth,
            DispatchConcurrency: b.DispatchConcurrency,
            CascadeConcurrency: b.CascadeConcurrency,
            Lease: TimeSpan.FromSeconds(b.LeaseSeconds),
            MaxAttempts: b.MaxAttempts,
            RetryBackoffMin: TimeSpan.FromSeconds(b.RetryBackoffMinSeconds),
            RetryBackoffMax: TimeSpan.FromSeconds(b.RetryBackoffMaxSeconds),
            BlockLaneOnPoison: b.OnPoison == "block_lane",
            DedupRetention: TimeSpan.FromHours(b.DedupRetentionHours),
            DeadRetention: TimeSpan.FromHours(b.DeadRetentionHours),
            RequireIdempotencyKey: b.RequireIdempotencyKey,
            TargetMaxConcurrency: (b.Targets ?? new Dictionary<string, IngressTargetEntry>())
                .Where(kv => kv.Value.MaxConcurrency > 0)
                .ToDictionary(kv => kv.Key, kv => kv.Value.MaxConcurrency, StringComparer.Ordinal),
            AcceptWhilePaused: b.AcceptWhilePaused,
            TargetLaneConcurrency: (b.Targets ?? new Dictionary<string, IngressTargetEntry>())
                .Where(kv => kv.Value.LaneConcurrency > 1)
                .ToDictionary(kv => kv.Key, kv => kv.Value.LaneConcurrency, StringComparer.Ordinal),
            ExactDepth: b.ExactDepth);
    }

    /// <summary>
    /// How long a submission waits before answering (RFC 7240 `Prefer`). Null waits until the entry is terminal.
    /// `wait=N` caps the wait at `min(N, max_prefer_wait_sec)`; `respond-async` (or `mode = "async"`) without `wait` answers at once.
    /// </summary>
    public (TimeSpan? Wait, string? Applied) ResolveWait(string? preferHeader)
    {
        var (respondAsync, waitSeconds) = ParsePrefer(preferHeader);
        if (waitSeconds is { } n)
        {
            var capped = Math.Min(n, MaxPreferWait.TotalSeconds);
            if (SyncWait is { } cap && !respondAsync && !AsyncByDefault) capped = Math.Min(capped, cap.TotalSeconds);
            var applied = $"wait={capped.ToString("0.###", CultureInfo.InvariantCulture)}";
            return (TimeSpan.FromSeconds(capped), respondAsync ? $"respond-async, {applied}" : applied);
        }
        if (respondAsync) return (TimeSpan.Zero, "respond-async");
        if (AsyncByDefault) return (TimeSpan.Zero, null);
        return (SyncWait, null);
    }

    public static (bool RespondAsync, double? WaitSeconds) ParsePrefer(string? header)
    {
        bool respondAsync = false;
        double? wait = null;
        if (string.IsNullOrWhiteSpace(header)) return (false, null);
        foreach (var raw in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = raw.Split(';', 2)[0].Trim();
            if (token.Equals("respond-async", StringComparison.OrdinalIgnoreCase)) respondAsync = true;
            else if (token.StartsWith("wait=", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(token[5..].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) && double.IsFinite(w) && w >= 0)
                wait = w;
        }
        return (respondAsync, wait);
    }
}

/// <summary>An external request that passed every edge check and is ready to be admitted.</summary>
public sealed record IngressSubmission(
    OrgEnvelope Envelope,
    string BodySha256,
    string IngressPod,
    string Authenticated = "none",
    string ResponseMode = "sync",
    string? Traceparent = null);

public sealed record IngressAdmitted(InboxEntry Entry, string ReceiptId, bool Duplicate, long LanePosition);

/// <summary>
/// The outputs an entry's cascade emitted, and whether that list is known to be whole: false when the entry was finished
/// without its cascade (a sweep, a skipped batch) or when its correlation has outputs no entry can be attributed (a reaper).
/// </summary>
public sealed record InboxEntryOutputs(IReadOnlyList<InboxOutput> Outputs, bool Complete);

/// <summary>
/// Durable ingress inbox for one org scope: admission (dedup, lane and scope depth, receipts), the output log fed by
/// the awaited <see cref="IOrgIngressEngine.DeliverExternalOutput"/> hook, completion waits, and the
/// <see cref="IngressDispatcher"/>. Hosts call <see cref="AdmitAsync"/> after their edge checks, then optionally
/// <see cref="WaitForTerminalAsync"/>.
/// </summary>
public sealed class IngressInbox : IAsyncDisposable
{
    public const string ReceiptPrefix = "rcpt_";
    /// <summary>The only text a client sees when the store fails; the exception is traced and flight-recorded instead.</summary>
    public const string StoreUnavailableMessage = "The inbox store is unavailable.";
    public const string ReceiptDomain = "autoorg.inbox_receipt.v1";

    private static readonly List<WeakReference<IngressInbox>> Live = [];

    private readonly IOrgIngressEngine _engine;
    private readonly bool _ownsStore;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<InboxEntry?>> _waiters = new(StringComparer.Ordinal);
    private readonly Func<ExternalOutputEvent, CancellationToken, Task> _outputHook;
    private readonly KeyValuePair<string, object?> _orgTag;
    private byte[]? _secret;
    private volatile bool _stopping;
    private volatile bool _scopeDeleted;
    private readonly TaskCompletionSource _admissionsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopAdmissions = new();
    private int _admissions;

    public string Scope { get; }
    public IOrgIngressEngine Engine => _engine;
    public string PodId { get; }
    public IInboxStore Store { get; }
    public IngressInboxOptions Options { get; }
    public IngressDispatcher Dispatcher { get; }
    public TimeProvider Time { get; }
    /// <summary>Last stats the dispatcher read from the store (refreshed about once a second while it runs).</summary>
    public InboxStats CachedStats => Dispatcher.CachedStats;

    /// <summary>True when this inbox also recovers the engine's outbox (see the constructor's <c>recoverOutboxes</c>).</summary>
    public bool RecoverOutboxes { get; }

    /// <param name="recoverOutboxes">
    /// Hosts without their own stale-batch reaper (standalone ingress, `aorg viz`) set this so a cascade whose delivery
    /// failed after the handoff is still finished: startup recovery, then the reaper's 2 s tick for batches older than
    /// 3 s. The appliance and control plane leave it off; they run the reaper themselves.
    /// </param>
    public IngressInbox(IOrgIngressEngine engine, IInboxStore store, IngressBindingEntry? binding, string? scope = null,
        string? podId = null, TimeProvider? timeProvider = null, bool ownsStore = false, bool recoverOutboxes = false)
    {
        RecoverOutboxes = recoverOutboxes;
        _engine = engine;
        Store = store;
        _ownsStore = ownsStore;
        Scope = scope ?? engine.ActiveBundle.Spec.Name;
        PodId = podId ?? Environment.MachineName;
        OrgBindingsLoader.ValidateIngressTargets(binding, engine.ActiveBundle.Spec);
        Options = IngressInboxOptions.From(binding);
        Time = timeProvider ?? TimeProvider.System;
        _orgTag = new("org.name", Scope);
        Dispatcher = new IngressDispatcher(this, engine);
        _outputHook = (ev, ct) => Store.AppendOutputAsync(Scope, InboxOutput.From(ev), ct);
        engine.DeliverExternalOutput += _outputHook;
        lock (Live) Live.Add(new WeakReference<IngressInbox>(this));
    }

    public void Start() => Dispatcher.Start();

    /// <summary>`rcpt_` + 128 bits of HMAC-SHA256 under the scope secret: unguessable, yet stable so a duplicate submission gets the same receipt.</summary>
    public async Task<string> ReceiptIdForAsync(string envelopeId, CancellationToken ct = default)
    {
        var secret = _secret ??= await Store.GetScopeSecretAsync(Scope, ct).ConfigureAwait(false);
        var mac = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(IngressLane.EncodeLengthPrefixed(ReceiptDomain, Scope, envelopeId)));
        return ReceiptPrefix + Convert.ToHexString(mac.AsSpan(0, 16)).ToLowerInvariant();
    }

    public static string HashReceipt(string receiptId) => InboxEntryCodec.Sha256Hex(receiptId);

    /// <summary>Admits one submission or throws <see cref="IngressRejectedException"/>. Never runs the envelope on the caller's token.</summary>
    public async Task<IngressAdmitted> AdmitAsync(IngressSubmission submission, CancellationToken ct = default)
    {
        var env = submission.Envelope;
        using var activity = OrgTelemetry.Source.StartActivity("org.ingress.admit");
        activity?.SetTag("org.name", Scope);
        activity?.SetTag("org.envelope_id", env.EnvelopeId);
        activity?.SetTag("org.correlation_id", env.CorrelationId);
        lock (_admissionsDrained)
        {
            if (_stopping)
                throw Reject(503, IngressRejectedException.ShuttingDown, 1, "The server is shutting down; retry on another replica.", activity);
            _admissions++;
        }
        try
        {
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopAdmissions.Token);
            return await AdmitCoreAsync(submission, activity, admission.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopAdmissions.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw Reject(503, IngressRejectedException.ShuttingDown, 1, "The server is shutting down; retry on another replica.", activity);
        }
        finally
        {
            lock (_admissionsDrained)
                if (--_admissions == 0 && _stopping) _admissionsDrained.TrySetResult();
        }
    }

    private async Task<IngressAdmitted> AdmitCoreAsync(IngressSubmission submission, Activity? activity, CancellationToken ct)
    {
        var env = submission.Envelope;
        if (string.IsNullOrWhiteSpace(env.CorrelationId) || env.Payload is null)
            throw Reject(400, IngressRejectedException.InvalidPayload, null,
                "A nonblank correlation ID and a payload are required.", activity);
        // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error: refuse it before it is queued.
        var spec = _engine.ActiveBundle.Spec;
        var msgDecl = spec.Messages.FirstOrDefault(m => m.Name == env.MsgType);
        if (msgDecl is not null)
        {
            try
            {
                OrgValueTypes.ValidateIngressPayload(spec, env.MsgType, env.Payload);
                env = env with { Payload = OrgValueTypes.CoercePayload(env.Payload, msgDecl) };
            }
            catch (OrgValueTypeException ex)
            {
                activity?.SetTag("org.ingress.decision", "rejected");
                OrgTelemetry.IngressRejected.Add(1, _orgTag, new("reason", IngressRejectedException.InvalidPayload));
                throw new IngressRejectedException(400, IngressRejectedException.InvalidPayload, null, ex.Message);
            }
        }

        if (env.RootEnvelopeId is null) env = env with { RootEnvelopeId = env.EnvelopeId };
        var laneConcurrency = Options.LaneConcurrency.GetValueOrDefault(env.Target, 1);
        var lane = IngressLane.For(_engine.ActiveBundle.Spec, env.Target, env.Payload, env.EnvelopeId, env.CorrelationId, laneConcurrency);
        activity?.SetTag("org.lane", lane);
        var bundle = _engine.ActiveBundle;
        string receiptId;
        InboxAdmitResult result;
        try
        {
            receiptId = await ReceiptIdForAsync(env.EnvelopeId, ct).ConfigureAwait(false);
            var entry = new InboxEntry(
                Scope, env, lane, 0,
                new InboxAdmissionInfo(InboxEntryCodec.Truncate(Time.GetUtcNow()), submission.IngressPod, submission.BodySha256,
                    bundle.LawSha256, bundle.ContractSha256, 0, submission.Traceparent ?? activity?.Id, submission.Authenticated, submission.ResponseMode),
                HashReceipt(receiptId));
            result = await Store.TryAdmitAsync(entry, new InboxLimits(Options.MaxLaneDepth, Options.MaxDepth, Options.ExactDepth), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The detail (connection strings, hosts, SDK text) stays server-side: trace, flight recorder, and stderr.
            activity?.AddException(ex);
            _engine.RecordIngressEvent(env.CorrelationId, "INGRESS_STORE_ERROR", $"{env.EnvelopeId}: {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine($"[ingress] inbox store admission failed for {Scope}/{env.EnvelopeId}: {ex}");
            throw Reject(503, IngressRejectedException.Unavailable, 1, StoreUnavailableMessage, activity);
        }
        activity?.SetTag("org.ingress.depth", result.ScopeDepth);

        switch (result.Decision)
        {
            case InboxAdmitDecision.Admitted:
                activity?.SetTag("org.ingress.decision", "admitted");
                OrgTelemetry.IngressAdmitted.Add(1, _orgTag, new("decision", "admitted"));
                _engine.RecordIngressEvent(env.CorrelationId, "INGRESS_QUEUED", $"{env.MsgType} -> {env.Target} lane position {result.LanePosition}");
                if (result.LanePosition == 0) Dispatcher.TryDispatchLane(lane, env.Target);
                Dispatcher.Signal();
                return new IngressAdmitted(result.Entry!, receiptId, false, result.LanePosition);
            case InboxAdmitDecision.Duplicate:
                activity?.SetTag("org.ingress.decision", "duplicate");
                OrgTelemetry.IngressAdmitted.Add(1, _orgTag, new("decision", "duplicate"));
                _engine.RecordIngressEvent(env.CorrelationId, "INGRESS_DEDUP", $"duplicate envelope {env.EnvelopeId} ({result.Entry!.Status})");
                return new IngressAdmitted(result.Entry!, receiptId, true, result.LanePosition);
            case InboxAdmitDecision.Conflict:
                throw Reject(409, IngressRejectedException.IdempotencyConflict, null,
                    $"Envelope '{env.EnvelopeId}' was already admitted with a different body.", activity, "conflict");
            case InboxAdmitDecision.LaneFull:
                throw Reject(429, IngressRejectedException.LaneFull, Dispatcher.RetryAfterSeconds(result.LaneDepth),
                    $"The lane for this key is full ({result.LaneDepth} of {Options.MaxLaneDepth} entries).", activity);
            default:
                throw Reject(503, IngressRejectedException.ScopeFull, Dispatcher.RetryAfterSeconds(result.ScopeDepth, Options.DispatchConcurrency),
                    $"The inbox is full ({result.ScopeDepth} of {Options.MaxDepth} entries).", activity);
        }
    }

    private IngressRejectedException Reject(int status, string code, int? retryAfter, string message, Activity? activity, string? reason = null)
    {
        activity?.SetTag("org.ingress.decision", status == 400 ? "rejected" : status == 409 ? "conflict" : "throttled");
        OrgTelemetry.IngressRejected.Add(1, _orgTag, new("reason", reason ?? code));
        _engine.RecordIngressEvent("system", "INGRESS_REJECTED", $"{code}: {message}");
        return new IngressRejectedException(status, code, retryAfter, message);
    }

    /// <summary>
    /// Waits until the entry is terminal or <paramref name="timeout"/> elapses (null = no limit) and returns its latest state.
    /// Cancelling <paramref name="ct"/> (a disconnected client) ends only the wait, never the work.
    /// </summary>
    public async Task<InboxEntry?> WaitForTerminalAsync(string envelopeId, TimeSpan? timeout, CancellationToken ct = default)
    {
        var deadline = timeout is { } t ? Time.GetUtcNow() + t : (DateTimeOffset?)null;
        var poll = Store.SafetyReconcileInterval < TimeSpan.FromSeconds(1) ? Store.SafetyReconcileInterval : TimeSpan.FromSeconds(1);
        TaskCompletionSource<InboxEntry?>? signal = null;
        InboxEntry? last = null;
        try
        {
            while (true)
            {
                signal = _waiters.GetOrAdd(envelopeId, _ => new TaskCompletionSource<InboxEntry?>(TaskCreationOptions.RunContinuationsAsynchronously));
                var entry = _scopeDeleted ? null : await Store.GetAsync(Scope, envelopeId, ct).ConfigureAwait(false);
                if (entry is null && _scopeDeleted && last is not null)
                    return last with { Status = InboxStatus.Dead, Outcome = InboxOutcome.OrgDeleted, LastError = $"Org '{Scope}' was deleted." };
                if (entry is null || InboxStatus.IsTerminal(entry.Status)) return entry;
                last = entry;
                var remaining = deadline is { } d ? d - Time.GetUtcNow() : poll;
                if (remaining <= TimeSpan.Zero) return entry;
                var delay = remaining < poll ? remaining : poll;
                try
                {
                    var notified = await signal.Task.WaitAsync(delay, Time, ct).ConfigureAwait(false);
                    if (notified is not null && !_scopeDeleted && InboxStatus.IsTerminal(notified.Status)) return notified;
                }
                catch (TimeoutException) { }
            }
        }
        finally
        {
            if (signal is not null) _waiters.TryRemove(new KeyValuePair<string, TaskCompletionSource<InboxEntry?>>(envelopeId, signal));
        }
    }

    /// <summary>Wakes local waiters on <paramref name="envelopeId"/> after its status changed.</summary>
    public void NotifyChanged(string envelopeId, InboxEntry? terminalEntry = null)
    {
        if (_waiters.TryRemove(envelopeId, out var tcs))
            tcs.TrySetResult(terminalEntry is not null && InboxStatus.IsTerminal(terminalEntry.Status) ? terminalEntry : null);
    }

    public async Task<InboxEntry?> FindByReceiptAsync(string receiptId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(receiptId) || !receiptId.StartsWith(ReceiptPrefix, StringComparison.Ordinal)) return null;
        var entry = await Store.FindByReceiptAsync(Scope, HashReceipt(receiptId), ct).ConfigureAwait(false);
        return entry is not null && entry.Scope == Scope ? entry : null;
    }

    /// <summary>
    /// Outputs attributed to <paramref name="entry"/>: emitted by its own cascade, never by another entry that reused its
    /// correlation id.
    /// </summary>
    public async Task<IReadOnlyList<InboxOutput>> OutputsForAsync(InboxEntry entry, CancellationToken ct = default)
        => (await EntryOutputsAsync(entry, ct).ConfigureAwait(false)).Outputs;

    /// <summary>The outputs attributed to <paramref name="entry"/> and whether they are known to be all of them.</summary>
    public async Task<InboxEntryOutputs> EntryOutputsAsync(InboxEntry entry, CancellationToken ct = default)
    {
        var all = await Store.ListOutputsAsync(Scope, entry.Envelope.CorrelationId, entry.Admission.AdmittedAtUtc, ct).ConfigureAwait(false);
        return new InboxEntryOutputs(
            all.Where(o => o.RootEnvelopeId == entry.EnvelopeId).ToList(),
            entry.OutputsComplete && all.All(o => o.RootEnvelopeId is not null));
    }

    /// <summary>Every replica reads and writes the same entries (`multi-writer`), so a cluster owner pod can complete them.</summary>
    public bool SharedStore => Store.Capabilities.Split(';').Contains("multi-writer");

    /// <summary>
    /// The org was deleted (control plane): stops admitting, stops the dispatcher (cancelling and awaiting its in-flight
    /// work, so none of it writes into the scope after the purge), ends open entries `dead(org_deleted)` and purges the
    /// scope. Local waiters answer with the dead entry, even when the purge fails (callers retry it).
    /// </summary>
    public async Task<int> DeleteScopeAsync(CancellationToken ct = default)
    {
        Dispatcher.Paused = true;
        await StopAsync(TimeSpan.Zero).ConfigureAwait(false);
        await _admissionsDrained.Task.WaitAsync(ct).ConfigureAwait(false);
        int ended;
        try { ended = await Store.DeleteScopeAsync(Scope, ct).ConfigureAwait(false); }
        finally
        {
            _scopeDeleted = true;
            foreach (var id in _waiters.Keys.ToList()) NotifyChanged(id);
        }
        if (ended > 0)
            _engine.RecordIngressEvent("system", "INGRESS_DEAD", $"{ended} open entries ended dead(org_deleted); scope {Scope} purged");
        return ended;
    }

    /// <summary>
    /// Called by the cluster owner pod after the cascade of an inbox root it committed at receiver-commit has drained:
    /// completes the shared entry with <c>outputsComplete = true</c>. The ingress pod records the handoff right after the
    /// owner's answer, so this waits briefly for <c>handed_off</c>; past that, the handed-off sweep completes the entry.
    /// </summary>
    public async Task<bool> CompleteForwardedRootAsync(string envelopeId, CancellationToken ct = default)
    {
        var deadline = Time.GetUtcNow() + (Options.Lease > TimeSpan.FromSeconds(30) ? Options.Lease : TimeSpan.FromSeconds(30));
        while (true)
        {
            var entry = await Store.GetAsync(Scope, envelopeId, ct).ConfigureAwait(false);
            if (entry is null || InboxStatus.IsTerminal(entry.Status)) return false;
            if (entry.Status == InboxStatus.HandedOff)
            {
                var completed = await Store.CompleteAsync(Scope, envelopeId, outputsComplete: true, Options.DedupRetention, ct).ConfigureAwait(false);
                if (completed)
                    _engine.RecordIngressEvent(entry.Envelope.CorrelationId, "INGRESS_COMPLETED", $"{envelopeId} cascade drained on {PodId}");
                NotifyChanged(envelopeId);
                return completed;
            }
            if (Time.GetUtcNow() >= deadline) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(50), Time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The receipt document (`GET /v1/inbox/{receiptId}`).</summary>
    public async Task<Dictionary<string, object?>> ReceiptAsync(InboxEntry entry, string receiptId, CancellationToken ct = default)
    {
        var outputs = entry.Status is InboxStatus.HandedOff or InboxStatus.Completed
            ? await EntryOutputsAsync(entry, ct).ConfigureAwait(false)
            : new InboxEntryOutputs([], entry.OutputsComplete);
        var position = await Store.LanePositionAsync(Scope, entry.EnvelopeId, ct).ConfigureAwait(false);
        return new Dictionary<string, object?>
        {
            ["receiptId"] = receiptId,
            ["status"] = entry.Status,
            ["outcome"] = entry.Outcome,
            ["correlationId"] = entry.Envelope.CorrelationId,
            ["envelopeId"] = entry.EnvelopeId,
            ["target"] = entry.Envelope.Target,
            ["msgType"] = entry.Envelope.MsgType,
            ["attempts"] = entry.Attempts,
            ["admittedAt"] = InboxEntryCodec.FormatTimestamp(entry.Admission.AdmittedAtUtc),
            ["handedOffAt"] = entry.HandedOffAtUtc is { } h ? InboxEntryCodec.FormatTimestamp(h) : null,
            ["completedAt"] = entry.CompletedAtUtc is { } c ? InboxEntryCodec.FormatTimestamp(c) : null,
            ["lastError"] = PublicError(entry),
            ["lanePosition"] = position,
            ["externalOutputs"] = outputs.Outputs.Select(o => new Dictionary<string, object?> { ["sender"] = o.Sender, ["msgType"] = o.MsgType, ["payload"] = o.Payload }).ToList(),
            ["outputsComplete"] = entry.Status switch
            {
                InboxStatus.Completed => outputs.Complete,
                InboxStatus.Failed when entry.Outcome == InboxOutcome.BudgetExceeded && !entry.OutputsComplete => false,
                _ => (bool?)null
            }
        };
    }

    /// <summary>HTTP status for a terminal entry: 200 completed, 404 target removed or org deleted, 422 route/contract/ensures, 409 cancelled, else 500.</summary>
    public static int TerminalStatusCode(InboxEntry entry) => entry.Status switch
    {
        InboxStatus.Completed => 200,
        InboxStatus.Cancelled => 409,
        InboxStatus.Failed when entry.Outcome == InboxOutcome.TargetRemoved => 404,
        InboxStatus.Dead when entry.Outcome == InboxOutcome.OrgDeleted => 404,
        InboxStatus.Failed when entry.Outcome is InboxOutcome.AclDenied or InboxOutcome.ContractViolation
            or InboxOutcome.EnsuresViolation or InboxOutcome.BudgetExceeded => 422,
        _ => 500
    };

    /// <summary>
    /// The error a submitter may see: route, contract, and removal errors verbatim; anything internal (exceptions behind
    /// retries, dead letters, `internal_error`) as "Internal server error.", like the synchronous path. Admin listings keep the detail.
    /// </summary>
    public static string? PublicError(InboxEntry entry)
        => entry.LastError is null ? null
            : entry.Outcome is InboxOutcome.AclDenied or InboxOutcome.ContractViolation or InboxOutcome.EnsuresViolation
                or InboxOutcome.BudgetExceeded or InboxOutcome.TargetRemoved or InboxOutcome.OrgDeleted
                ? entry.LastError
                : "Internal server error.";

    /// <summary>`Retry-After` for an open receipt: about one dispatch round.</summary>
    public int ReceiptRetryAfterSeconds(long? lanePosition) => Dispatcher.RetryAfterSeconds(Math.Max(1, (lanePosition ?? 0) + 1));

    /// <summary>Stops admitting, then stops the dispatcher, releasing leases it could not finish within <paramref name="grace"/>.</summary>
    public async Task StopAsync(TimeSpan grace)
    {
        lock (_admissionsDrained)
        {
            if (!_stopping && _admissions > 0) _stopAdmissions.CancelAfter(grace);
            _stopping = true;
            if (_admissions == 0) _admissionsDrained.TrySetResult();
        }
        // Start the dispatcher grace period immediately. An uncooperative store must still
        // finish before deletion or disposal, but cannot hold up the host's stopping callback.
        var stopping = Dispatcher.StopAsync(grace);
        if (!_admissionsDrained.Task.IsCompleted)
            await Task.WhenAny(_admissionsDrained.Task, Task.Delay(grace)).ConfigureAwait(false);
        await stopping.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        await _admissionsDrained.Task.ConfigureAwait(false);
        _stopAdmissions.Dispose();
        _engine.DeliverExternalOutput -= _outputHook;
        foreach (var w in _waiters.Values) w.TrySetResult(null);
        if (_ownsStore && Store is IDisposable d) d.Dispose();
    }

    internal static IEnumerable<Measurement<long>> ObserveDepth() => Observe(i => new Measurement<long>(i.CachedStats.Depth, i._orgTag));
    internal static IEnumerable<Measurement<double>> ObserveOldestAge() => Observe(i => new Measurement<double>(i.CachedStats.OldestAgeSeconds, i._orgTag));

    private static List<T> Observe<T>(Func<IngressInbox, T> read)
    {
        var list = new List<T>();
        lock (Live)
        {
            Live.RemoveAll(w => !w.TryGetTarget(out var i) || i._stopping);
            foreach (var w in Live)
                if (w.TryGetTarget(out var i)) list.Add(read(i));
        }
        return list;
    }
}

/// <summary>
/// Leased lane-head dispatcher for one inbox (`docs/server.md`, "Durable ingress inbox"). Claims up to
/// `dispatch_concurrency` free lane heads (skipping targets at `max_concurrency` and pausing while the cascade pool is
/// full), renews each lease every `lease_sec/3`, runs the entry on a lease-linked token (never a request token), and
/// releases the lane at the durable receiver point. Retries use full-jitter exponential backoff; after `max_attempts`
/// the entry is dead-lettered and `on_poison` decides whether the lane moves on. Shutdown releases unfinished leases.
/// </summary>
public sealed class IngressDispatcher
{
    private const double EwmaAlpha = 0.2;

    private readonly IngressInbox _inbox;
    private readonly IOrgIngressEngine _engine;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _stopClaiming = new();
    private readonly CancellationTokenSource _hardStop = new();
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    // Reserved or running claims per target, guarded by _gate with _dispatching.
    private readonly Dictionary<string, int> _targetInflight = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly KeyValuePair<string, object?> _orgTag;
    private Task? _loop;
    private int _dispatching;
    private int _cascading;
    private volatile bool _paused;
    private double? _ewmaServiceSeconds;
    private DateTimeOffset _lastHousekeeping = DateTimeOffset.MinValue;
    private DateTimeOffset _lastStats = DateTimeOffset.MinValue;

    public string Owner { get; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    public bool Running => _loop is { IsCompleted: false } && !_stopClaiming.IsCancellationRequested;
    /// <summary>Claims reserved or running (the background loop and the inline fast path share these slots).</summary>
    public int Dispatching => Volatile.Read(ref _dispatching);
    public int Cascading => Volatile.Read(ref _cascading);
    public InboxStats CachedStats { get; private set; } = InboxStats.Empty;

    /// <summary>
    /// While set, no lane head is claimed (a paused or upgrading control-plane org). Entries already leased finish;
    /// clearing it wakes the loop, which drains the backlog in lane order.
    /// </summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (!value) Signal();
        }
    }

    /// <summary>
    /// Checked before every claim batch and inline claim (control-plane generation fencing). Returning false skips the
    /// claim; the host re-mounts the org and the next wakeup claims against the current bundle.
    /// </summary>
    public Func<CancellationToken, Task<bool>>? ClaimFence { get; set; }
    /// <summary>
    /// Entries in `handed_off` longer than this, whose cascade worker stopped renewing its lease, are assumed orphaned by a
    /// crash and completed with `outputsComplete = false`.
    /// </summary>
    public TimeSpan HandoffSweepAge { get; set; }
    public TimeSpan HousekeepingInterval { get; set; } = TimeSpan.FromSeconds(30);

    internal IngressDispatcher(IngressInbox inbox, IOrgIngressEngine engine)
    {
        _inbox = inbox;
        _engine = engine;
        _orgTag = new("org.name", inbox.Scope);
        HandoffSweepAge = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMinutes(5).Ticks, inbox.Options.Lease.Ticks * 10));
    }

    private IngressInboxOptions Options => _inbox.Options;
    private IInboxStore Store => _inbox.Store;
    private int FreeSlots => Math.Min(Options.DispatchConcurrency - Dispatching, Options.CascadeConcurrency - Cascading);

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null) return;
            _ = Store.StartWakeupListenerAsync(scope => { if (scope == _inbox.Scope) Signal(); }, _stopClaiming.Token);
            _loop = Task.Run(() => LoopAsync(_stopClaiming.Token));
            if (_inbox.RecoverOutboxes) Track(Task.Run(() => RecoverOutboxesAsync(_stopClaiming.Token)));
        }
    }

    public void Signal()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>`ceil(depth × ewma service time ÷ parallelism)` clamped to [1, 300] s.</summary>
    public int RetryAfterSeconds(long depth, int parallelism = 1)
        => IngressAdmissionController.ComputeRetryAfterSeconds(_ewmaServiceSeconds is { } e ? e / Math.Max(1, parallelism) : null, (int)Math.Min(int.MaxValue, Math.Max(1, depth)));

    /// <summary>The appliance's stale-batch reaper cadence: a 2 s tick redelivering batches pending at least 3 s.</summary>
    public static readonly TimeSpan OutboxReapInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan OutboxReapMinAge = TimeSpan.FromSeconds(3);

    /// <summary>Startup recovery, then the stale-batch reaper, for hosts that run no reaper of their own.</summary>
    private async Task RecoverOutboxesAsync(CancellationToken stop)
    {
        // Not RecoverPendingOutboxesAsync, where one call that hangs or fails keeps the other actors waiting.
        try { await _engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, stop).ConfigureAwait(false); }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            _engine.RecordIngressEvent("system", "INGRESS_RECOVERY_FAILED", $"startup outbox recovery: {ex.Message}");
        }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(OutboxReapInterval, _inbox.Time, stop).ConfigureAwait(false);
                await _engine.RecoverStaleDistributedOutboxesAsync(OutboxReapMinAge, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch { /* retry next tick */ }
        }
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await ClaimAndRunAsync(stop).ConfigureAwait(false);
                await HousekeepingAsync(stop).ConfigureAwait(false);
                await _wake.WaitAsync(Store.SafetyReconcileInterval, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch
            {
                try { await Task.Delay(Store.SafetyReconcileInterval, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ClaimAndRunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested && FreeSlots > 0 && !Paused)
        {
            if (ClaimFence is { } fence && !await fence(stop).ConfigureAwait(false)) return;
            if (Reserve(null, out var excluded) is not { } reservation) return;
            IReadOnlyList<InboxClaim> claims = [];
            try { claims = await Store.ClaimLaneHeadsAsync(_inbox.Scope, Owner, reservation.Slots, Options.Lease, excluded, stop).ConfigureAwait(false); }
            finally { Settle(reservation, claims); }
            if (claims.Count == 0) return;
            foreach (var claim in claims) Launch(claim);
        }
    }

    /// <summary>Dispatch slots and per-target slots taken before a claim, so concurrent claimers never overrun a cap.</summary>
    private sealed record Reservation(int Slots, Dictionary<string, int> Targets);

    /// <summary>
    /// Atomically reserves up to the free dispatch slots for one claim. <paramref name="target"/> reserves one slot for an
    /// inline claim; null reserves a batch no larger than any capped target's remaining capacity, held for each of them.
    /// </summary>
    private Reservation? Reserve(string? target, out List<string> excluded)
    {
        lock (_gate)
        {
            excluded = Options.TargetMaxConcurrency.Where(kv => _targetInflight.GetValueOrDefault(kv.Key) >= kv.Value).Select(kv => kv.Key).ToList();
            var slots = Math.Min(target is null ? int.MaxValue : 1, FreeSlots);
            if (slots <= 0 || (target is not null && excluded.Contains(target))) return null;
            var capped = target is null
                ? Options.TargetMaxConcurrency.Where(kv => kv.Value > _targetInflight.GetValueOrDefault(kv.Key)).ToList()
                : Options.TargetMaxConcurrency.Where(kv => kv.Key == target).ToList();
            foreach (var (t, max) in capped) slots = Math.Min(slots, max - _targetInflight.GetValueOrDefault(t));
            var reservation = new Reservation(slots, capped.ToDictionary(kv => kv.Key, _ => slots, StringComparer.Ordinal));
            _dispatching += slots;
            foreach (var (t, n) in reservation.Targets) _targetInflight[t] = _targetInflight.GetValueOrDefault(t) + n;
            return reservation;
        }
    }

    /// <summary>Keeps the reserved slots the claims use and returns the rest.</summary>
    private void Settle(Reservation reservation, IReadOnlyList<InboxClaim> claims)
    {
        lock (_gate)
        {
            _dispatching -= reservation.Slots - claims.Count;
            foreach (var (t, n) in reservation.Targets)
                _targetInflight[t] = _targetInflight.GetValueOrDefault(t) - (n - claims.Count(c => c.Entry.Envelope.Target == t));
            foreach (var claim in claims.Where(c => !reservation.Targets.ContainsKey(c.Entry.Envelope.Target)))
                _targetInflight[claim.Entry.Envelope.Target] = _targetInflight.GetValueOrDefault(claim.Entry.Envelope.Target) + 1;
        }
    }

    /// <summary>
    /// Inline fast path: claims and runs <paramref name="laneKey"/>'s head right away when this pod has a free slot.
    /// <paramref name="target"/> names the head's target for free lanes, whose key does not, so per-target caps still apply.
    /// </summary>
    public void TryDispatchLane(string laneKey, string? target = null)
    {
        if (_loop is null || _stopClaiming.IsCancellationRequested || Paused) return;
        target ??= IngressLane.TargetOf(laneKey) ?? "";
        if (Reserve(target, out _) is not { } reservation) return;
        Track(Task.Run(async () =>
        {
            IReadOnlyList<InboxClaim> claims = [];
            try
            {
                if (ClaimFence is { } fence && !await fence(_stopClaiming.Token).ConfigureAwait(false)) return;
                if (await Store.TryClaimLaneAsync(_inbox.Scope, laneKey, Owner, Options.Lease, _stopClaiming.Token).ConfigureAwait(false) is { } claim)
                    claims = [claim];
            }
            catch { Signal(); }
            finally { Settle(reservation, claims); }
            if (claims.Count == 0) Signal();
            foreach (var claim in claims) Launch(claim);
        }));
    }

    /// <summary>Runs a claim whose dispatch and target slots <see cref="Settle"/> already counted.</summary>
    private void Launch(InboxClaim claim) => Track(RunAsync(claim));

    private void Track(Task task)
    {
        _running.TryAdd(task, 0);
        _ = task.ContinueWith(t => { _running.TryRemove(t, out _); _ = t.Exception; }, TaskScheduler.Default);
    }

    private async Task RunAsync(InboxClaim claim)
    {
        await Task.Yield();
        var entry = claim.Entry;
        var env = entry.Envelope;
        var started = Stopwatch.GetTimestamp();
        using var leaseCts = CancellationTokenSource.CreateLinkedTokenSource(_hardStop.Token);
        var lost = new StrongBox();
        using var stopRenewal = new CancellationTokenSource();
        var renewal = RenewAsync(claim, leaseCts, lost, stopRenewal.Token);
        bool slotHeld = true;
        void FreeSlot()
        {
            if (!slotHeld) return;
            slotHeld = false;
            lock (_gate)
            {
                _dispatching--;
                _targetInflight[env.Target] = Math.Max(0, _targetInflight.GetValueOrDefault(env.Target) - 1);
            }
            Signal();
        }

        OrgTelemetry.IngressAttempts.Add(1, _orgTag);
        OrgTelemetry.IngressInflight.Add(1, _orgTag);
        if (entry.Attempts == 1)
            OrgTelemetry.IngressQueueWait.Record(Math.Max(0, (_inbox.Time.GetUtcNow() - entry.Admission.AdmittedAtUtc).TotalSeconds), _orgTag);

        using var activity = StartDispatchActivity(entry);
        try
        {
            if (entry.Attempts > Options.MaxAttempts)
            {
                await DeadLetterAsync(claim, entry.LastError ?? "The lease expired on every attempt.", stopRenewal, renewal).ConfigureAwait(false);
                return;
            }
            var spec = _engine.ActiveBundle.Spec;
            if (!ExternalIngressGuard.ValidateTarget(spec, env.Target, out var targetErr))
            {
                await FinishAsync(claim, new InboxTransition.Fail(InboxOutcome.TargetRemoved, targetErr, Options.DedupRetention), stopRenewal, renewal).ConfigureAwait(false);
                return;
            }
            if (!ExternalIngressGuard.Validate(spec, env.Sender, env.MsgType, out var spoofErr)
                || !ExternalIngressGuard.ValidateRoute(spec, env.Target, env.Sender, env.MsgType, out spoofErr))
            {
                await FinishAsync(claim, new InboxTransition.Fail(InboxOutcome.AclDenied, spoofErr, Options.DedupRetention), stopRenewal, renewal).ConfigureAwait(false);
                return;
            }

            // `lane_release = "completed"` must hold the lane until the cascade drained everywhere. Handoff mode lets a
            // cluster owner answer at its commit only when it can complete the entry in a store this pod shares.
            var awaitForwarded = !Options.ReleaseAtHandoff || !_inbox.SharedStore;
            var handoff = await _engine.SubmitExternalWithHandoffAsync(env, leaseCts.Token, awaitForwarded).ConfigureAwait(false);
            var serviceSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
            OrgTelemetry.IngressHandoffLatency.Record(serviceSeconds, _orgTag);
            lock (_gate) _ewmaServiceSeconds = _ewmaServiceSeconds is { } prev ? prev + EwmaAlpha * (serviceSeconds - prev) : serviceSeconds;
            activity?.SetTag("org.outcome", handoff.Outcome);
            activity?.SetTag("org.ingress.executed_pod", handoff.ExecutedPod);
            var pod = string.IsNullOrEmpty(handoff.ExecutedPod) ? _inbox.PodId : handoff.ExecutedPod;

            if (handoff.Outcome == InboxOutcome.BudgetExceeded)
            {
                await FinishAsync(claim, new InboxTransition.Fail(InboxOutcome.BudgetExceeded, BudgetExceededError(env), Options.DedupRetention), stopRenewal, renewal).ConfigureAwait(false);
                return;
            }

            if (Options.ReleaseAtHandoff)
            {
                await StopRenewalAsync(stopRenewal, renewal).ConfigureAwait(false);
                if (!await Store.TransitionAsync(claim, new InboxTransition.HandOff(handoff.Outcome, pod), CancellationToken.None).ConfigureAwait(false))
                {
                    LeaseLost(entry);
                    // The batches are durable and lease-protected; delivering them now only saves the reaper's delay.
                    Track(DeliverQuietlyAsync(handoff));
                    return;
                }
                _engine.RecordIngressEvent(env.CorrelationId, "INGRESS_HANDOFF", $"{env.EnvelopeId} {handoff.Outcome} on {pod}");
                Interlocked.Increment(ref _cascading);
                FreeSlot();
                var handedOffAt = InboxEntryCodec.Truncate(_inbox.Time.GetUtcNow());
                var handedOffEntry = entry with { Status = InboxStatus.HandedOff, Outcome = handoff.Outcome, ExecutedPod = pod, HandedOffAtUtc = handedOffAt, LastError = null };
                await CascadeAsync(handedOffEntry, handoff).ConfigureAwait(false);
            }
            else
            {
                var delivered = await _engine.DeliverPendingAsync(handoff, leaseCts.Token, awaitForwardedCascade: true).ConfigureAwait(false);
                if (delivered && !handoff.Incomplete)
                    await FinishAsync(claim, new InboxTransition.Complete(handoff.Outcome, pod, Options.DedupRetention), stopRenewal, renewal).ConfigureAwait(false);
                else
                {
                    // Another deliverer owns part of the cascade: release the lane without claiming the cascade finished.
                    await FinishAsync(claim, new InboxTransition.HandOff(handoff.Outcome, pod), stopRenewal, renewal).ConfigureAwait(false);
                    await Store.CompleteAsync(_inbox.Scope, env.EnvelopeId, outputsComplete: false, Options.DedupRetention, CancellationToken.None).ConfigureAwait(false);
                    _inbox.NotifyChanged(env.EnvelopeId);
                }
                _engine.RecordIngressEvent(env.CorrelationId, "INGRESS_HANDOFF", $"{env.EnvelopeId} {handoff.Outcome} on {pod} (completed)");
                OrgTelemetry.IngressEndToEnd.Record(Math.Max(0, (_inbox.Time.GetUtcNow() - entry.Admission.AdmittedAtUtc).TotalSeconds), _orgTag);
            }
        }
        catch (OperationCanceledException) when (lost.Value)
        {
            LeaseLost(entry);
        }
        catch (OperationCanceledException) when (_hardStop.IsCancellationRequested)
        {
            await StopRenewalAsync(stopRenewal, renewal).ConfigureAwait(false);
            try { await Store.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false); } catch { }
        }
        catch (OrgSecurityViolationException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            var toolDenied = ex is ToolBudgetExceededException;
            var outcome = toolDenied ? InboxOutcome.BudgetExceeded : ClassifyViolation(ex.Message);
            await FinishAsync(claim, new InboxTransition.Fail(outcome, ex.Message, Options.DedupRetention)
                { OutputsComplete = !toolDenied }, stopRenewal, renewal).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OrgConfigurationException or NotSupportedException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _engine.RecordIngressEvent(env.CorrelationId, "INGRESS_CONFIG_ERROR", $"{env.EnvelopeId} permanent configuration error: {ex.Message}");
            await FinishAsync(claim, new InboxTransition.Fail(InboxOutcome.InternalError, ex.Message, Options.DedupRetention), stopRenewal, renewal).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            if (IsPeerRejection(ex, out var peerOutcome))
                await FinishAsync(claim, new InboxTransition.Fail(peerOutcome, ex.Message, Options.DedupRetention), stopRenewal, renewal).ConfigureAwait(false);
            else if (entry.Attempts >= Options.MaxAttempts)
                await DeadLetterAsync(claim, ex.Message, stopRenewal, renewal).ConfigureAwait(false);
            else
            {
                var next = _inbox.Time.GetUtcNow() + Backoff(entry.Attempts);
                await StopRenewalAsync(stopRenewal, renewal).ConfigureAwait(false);
                if (await Store.TransitionAsync(claim, new InboxTransition.Retry(next, ex.Message), CancellationToken.None).ConfigureAwait(false))
                    _engine.RecordIngressEvent(env.CorrelationId, "INGRESS_RETRY", $"{env.EnvelopeId} attempt {entry.Attempts} failed: {ex.Message}");
                else LeaseLost(entry);
            }
        }
        finally
        {
            await StopRenewalAsync(stopRenewal, renewal).ConfigureAwait(false);
            OrgTelemetry.IngressInflight.Add(-1, _orgTag);
            FreeSlot();
        }
    }

    private async Task DeliverQuietlyAsync(IngressHandoff handoff)
    {
        try { await _engine.DeliverPendingAsync(handoff, _hardStop.Token).ConfigureAwait(false); }
        catch { }
    }

    private Activity? StartDispatchActivity(InboxEntry entry)
    {
        var admitContext = !string.IsNullOrEmpty(entry.Admission.Traceparent)
            && ActivityContext.TryParse(entry.Admission.Traceparent, null, out var parsed) ? parsed : default;
        Activity? activity;
        if (admitContext != default && entry.Admission.ResponseMode == "sync")
            activity = OrgTelemetry.Source.StartActivity("org.ingress.dispatch", ActivityKind.Internal, admitContext);
        else
            activity = OrgTelemetry.Source.StartActivity("org.ingress.dispatch", ActivityKind.Internal, default(ActivityContext),
                links: admitContext != default ? [new ActivityLink(admitContext)] : null);
        activity?.SetTag("org.name", _inbox.Scope);
        activity?.SetTag("org.envelope_id", entry.EnvelopeId);
        activity?.SetTag("org.correlation_id", entry.Envelope.CorrelationId);
        activity?.SetTag("org.lane", entry.LaneKey);
        activity?.SetTag("org.ingress.attempt", entry.Attempts);
        activity?.SetTag("org.ingress.queue_ms", Math.Max(0, (_inbox.Time.GetUtcNow() - entry.Admission.AdmittedAtUtc).TotalMilliseconds));
        return activity;
    }

    private async Task CascadeAsync(InboxEntry entry, IngressHandoff handoff)
    {
        try
        {
            if (handoff.CascadeOnOwner)
            {
                // The owner pod drains the cascade and completes the shared entry; the handed-off sweep covers its crash.
                _engine.RecordIngressEvent(entry.Envelope.CorrelationId, "INGRESS_CASCADE_ON_OWNER", $"{entry.EnvelopeId} on {handoff.ExecutedPod}");
                return;
            }
            bool delivered;
            using (var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(_hardStop.Token))
            {
                var renewal = RenewHandoffAsync(entry.EnvelopeId, heartbeat.Token);
                try { delivered = await _engine.DeliverPendingAsync(handoff, _hardStop.Token, awaitForwardedCascade: true).ConfigureAwait(false); }
                finally { await StopRenewalAsync(heartbeat, renewal).ConfigureAwait(false); }
            }
            // Skipped batches, or a redelivered root whose first delivery still owns batches, leave the cascade to others.
            var outputsComplete = delivered && !handoff.Incomplete;
            var completed = await Store.CompleteAsync(_inbox.Scope, entry.EnvelopeId, outputsComplete: outputsComplete, Options.DedupRetention, CancellationToken.None).ConfigureAwait(false);
            if (completed)
            {
                var completedAt = InboxEntryCodec.Truncate(_inbox.Time.GetUtcNow());
                _inbox.NotifyChanged(entry.EnvelopeId, entry with
                {
                    Status = InboxStatus.Completed,
                    OutputsComplete = outputsComplete,
                    NextAttemptAtUtc = null,
                    CompletedAtUtc = completedAt,
                    ExpiresAtUtc = completedAt + Options.DedupRetention
                });
            }
            OrgTelemetry.IngressEndToEnd.Record(Math.Max(0, (_inbox.Time.GetUtcNow() - entry.Admission.AdmittedAtUtc).TotalSeconds), _orgTag);
        }
        catch (ToolBudgetExceededException ex)
        {
            // The root already committed and released its lane. Its dead-lettered suffix cannot produce complete outputs.
            _engine.RecordIngressEvent(entry.Envelope.CorrelationId, "INGRESS_BUDGET_EXCEEDED", $"{entry.EnvelopeId}: {ex.Message}");
            await Store.CompleteAsync(_inbox.Scope, entry.EnvelopeId, outputsComplete: false, Options.DedupRetention, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The pending batches are durable; the stale-batch reaper (or startup recovery) delivers them and the
            // handed-off sweep completes the entry with outputsComplete = false.
            _engine.RecordIngressEvent(entry.Envelope.CorrelationId, "INGRESS_CASCADE_DEFERRED", $"{entry.EnvelopeId}: {ex.Message}");
            if (!_hardStop.IsCancellationRequested)
                Console.Error.WriteLine($"[ingress] cascade deferred for {_inbox.Scope}/{entry.EnvelopeId} (corr={entry.Envelope.CorrelationId}): {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _cascading);
            _inbox.NotifyChanged(entry.EnvelopeId);
            Signal();
        }
    }

    /// <summary>
    /// Keeps this pod's claim on a handed-off entry whose cascade it is draining, so the handed-off sweep, which completes
    /// only entries whose worker's lease expired, never mistakes a long cascade for an orphan.
    /// </summary>
    private async Task RenewHandoffAsync(string envelopeId, CancellationToken stop)
    {
        var period = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(50).Ticks, Options.Lease.Ticks / 3));
        var initialDelay = TimeSpan.FromTicks(Math.Min(period.Ticks, Math.Max(TimeSpan.FromMilliseconds(25).Ticks, HandoffSweepAge.Ticks / 2)));
        try
        {
            await Task.Delay(initialDelay, _inbox.Time, stop).ConfigureAwait(false);
            while (true)
            {
                try { await Store.RenewHandoffAsync(_inbox.Scope, envelopeId, Options.Lease, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch { /* the next beat retries */ }
                await Task.Delay(period, _inbox.Time, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task FinishAsync(InboxClaim claim, InboxTransition transition, CancellationTokenSource stopRenewal, Task renewal)
    {
        await StopRenewalAsync(stopRenewal, renewal).ConfigureAwait(false);
        if (!await Store.TransitionAsync(claim, transition, CancellationToken.None).ConfigureAwait(false))
        {
            LeaseLost(claim.Entry);
            return;
        }
        if (transition is InboxTransition.Fail f)
            _engine.RecordIngressEvent(claim.Entry.Envelope.CorrelationId, "INGRESS_FAILED", $"{claim.Entry.EnvelopeId} {f.Outcome}: {f.Error}");
        _inbox.NotifyChanged(claim.Entry.EnvelopeId);
    }

    private async Task DeadLetterAsync(InboxClaim claim, string error, CancellationTokenSource stopRenewal, Task renewal)
    {
        await StopRenewalAsync(stopRenewal, renewal).ConfigureAwait(false);
        if (!await Store.TransitionAsync(claim, new InboxTransition.Dead(error, Options.BlockLaneOnPoison, Options.DeadRetention), CancellationToken.None).ConfigureAwait(false))
        {
            LeaseLost(claim.Entry);
            return;
        }
        OrgTelemetry.IngressDeadLettered.Add(1, _orgTag);
        _engine.RecordIngressEvent(claim.Entry.Envelope.CorrelationId, "INGRESS_DEAD",
            $"{claim.Entry.EnvelopeId} after {claim.Entry.Attempts} attempts{(Options.BlockLaneOnPoison ? " (lane blocked)" : "")}: {error}");
        _inbox.NotifyChanged(claim.Entry.EnvelopeId);
    }

    private void LeaseLost(InboxEntry entry)
    {
        OrgTelemetry.IngressLeaseLost.Add(1, _orgTag);
        _engine.RecordIngressEvent(entry.Envelope.CorrelationId, "INGRESS_LEASE_LOST", $"{entry.EnvelopeId} lane lease was taken over; the new holder redelivers it");
    }

    private sealed class StrongBox
    {
        public volatile bool Value;
    }

    private async Task RenewAsync(InboxClaim claim, CancellationTokenSource leaseCts, StrongBox lost, CancellationToken stop)
    {
        var period = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(50).Ticks, Options.Lease.Ticks / 3));
        try
        {
            while (true)
            {
                await Task.Delay(period, _inbox.Time, stop).ConfigureAwait(false);
                bool held;
                try { held = await Store.RenewAsync(claim, Options.Lease, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch { continue; }
                if (!held)
                {
                    lost.Value = true;
                    try { leaseCts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task StopRenewalAsync(CancellationTokenSource stopRenewal, Task renewal)
    {
        try { stopRenewal.Cancel(); } catch (ObjectDisposedException) { }
        try { await renewal.ConfigureAwait(false); } catch { }
    }

    /// <summary>Full jitter: uniform in [0, min(max, min × 2^(attempt-1))].</summary>
    private TimeSpan Backoff(int attempt)
    {
        var cap = Math.Min(Options.RetryBackoffMax.TotalSeconds, Options.RetryBackoffMin.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1)));
        return TimeSpan.FromSeconds(Random.Shared.NextDouble() * cap);
    }

    public static string ClassifyViolation(string message)
    {
        if (message.Contains("ACL Deny", StringComparison.Ordinal)) return InboxOutcome.AclDenied;
        if (message.StartsWith("Budget", StringComparison.Ordinal)) return InboxOutcome.BudgetExceeded;
        if (message.Contains("ensures", StringComparison.OrdinalIgnoreCase)) return InboxOutcome.EnsuresViolation;
        return InboxOutcome.ContractViolation;
    }

    /// <summary>The receiver's budget refused the root: a non-retryable failure (422), never a completion.</summary>
    public static string BudgetExceededError(OrgEnvelope env) => $"Budget exceeded for correlation '{env.CorrelationId}' at '{env.Target}'.";

    /// <summary>A rendezvous owner answered 4xx (other than 429): the entry is not retryable.</summary>
    private static bool IsPeerRejection(Exception ex, out string outcome)
    {
        outcome = InboxOutcome.ContractViolation;
        if (ex is not InvalidOperationException || !ex.Message.StartsWith("Peer '", StringComparison.Ordinal)) return false;
        if (ex.Message.Contains("(404)", StringComparison.Ordinal)) { outcome = InboxOutcome.TargetRemoved; return true; }
        if (ex.Message.Contains("(422)", StringComparison.Ordinal))
        {
            outcome = ClassifyViolation(ex.Message);
            return true;
        }
        return false;
    }

    private async Task HousekeepingAsync(CancellationToken stop)
    {
        var now = _inbox.Time.GetUtcNow();
        if (now - _lastStats >= TimeSpan.FromSeconds(1))
        {
            _lastStats = now;
            try { CachedStats = await Store.StatsAsync(_inbox.Scope, 10, stop).ConfigureAwait(false); } catch (Exception) when (!stop.IsCancellationRequested) { }
        }
        if (now - _lastHousekeeping < HousekeepingInterval) return;
        _lastHousekeeping = now;
        try
        {
            await Store.SweepHandedOffAsync(_inbox.Scope, HandoffSweepAge, Options.DedupRetention, stop).ConfigureAwait(false);
            await Store.PurgeExpiredAsync(Options.DedupRetention, 1000, stop).ConfigureAwait(false);
        }
        catch (Exception) when (!stop.IsCancellationRequested) { }
    }

    /// <summary>Forces a stats refresh and housekeeping pass (used by health checks and tests).</summary>
    public async Task<InboxStats> RefreshStatsAsync(CancellationToken ct = default)
    {
        CachedStats = await Store.StatsAsync(_inbox.Scope, 10, ct).ConfigureAwait(false);
        return CachedStats;
    }

    /// <summary>Stops claiming, lets in-flight work finish within <paramref name="grace"/>, then cancels it and releases the leases.</summary>
    public async Task StopAsync(TimeSpan grace)
    {
        if (!_stopClaiming.IsCancellationRequested) _stopClaiming.Cancel();
        if (_loop is { } loop)
        {
            try { await loop.ConfigureAwait(false); } catch { }
        }
        var pending = _running.Keys.ToArray();
        if (pending.Length > 0)
        {
            try { await Task.WhenAll(pending).WaitAsync(grace).ConfigureAwait(false); } catch { }
        }
        if (!_hardStop.IsCancellationRequested) _hardStop.Cancel();
        pending = _running.Keys.ToArray();
        if (pending.Length > 0)
        {
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        }
    }
}
