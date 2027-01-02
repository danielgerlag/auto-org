using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>Inbox entry statuses (`autoorg.ingress.v1` <c>status</c>).</summary>
public static class InboxStatus
{
    public const string Queued = "queued";
    public const string Leased = "leased";
    public const string HandedOff = "handed_off";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Dead = "dead";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All = [Queued, Leased, HandedOff, Completed, Failed, Dead, Cancelled];

    /// <summary>Waiting for, or holding, its lane.</summary>
    public static bool IsOpen(string status) => status is Queued or Leased;
    /// <summary>No further transition happens without an admin action.</summary>
    public static bool IsTerminal(string status) => status is Completed or Failed or Dead or Cancelled;
}

/// <summary>Shared outcome vocabulary for inbox entries, identical in every runtime and host.</summary>
public static class InboxOutcome
{
    public const string Committed = "committed";
    public const string DuplicateIgnored = "duplicate_ignored";
    public const string GuardBlocked = "guard_blocked";
    public const string Stashed = "stashed";
    public const string AgentCompleted = "agent_completed";
    public const string StatelessCompleted = "stateless_completed";
    public const string AclDenied = "acl_denied";
    public const string ContractViolation = "contract_violation";
    public const string EnsuresViolation = "ensures_violation";
    public const string BudgetExceeded = "budget_exceeded";
    public const string TargetRemoved = "target_removed";
    public const string InternalError = "internal_error";
    /// <summary>Control plane only: the org was deleted while the entry was open (`dead(org_deleted)`).</summary>
    public const string OrgDeleted = "org_deleted";
}

/// <summary>Admission context captured with an entry; the raw request is gone once it is admitted.</summary>
public sealed record InboxAdmissionInfo(
    DateTimeOffset AdmittedAtUtc,
    string IngressPod,
    string BodySha256,
    string LawSha256 = "",
    string ContractSha256 = "",
    long Generation = 0,
    string? Traceparent = null,
    string Authenticated = "none",
    string ResponseMode = "sync");

/// <summary>
/// One admitted envelope waiting for, or delivered to, its receiver. The store contract is receiver-centric: entries are
/// keyed by <c>(Scope, EnvelopeId)</c> and ordered within a receiver lane (<see cref="IngressLane"/>) by <see cref="LaneSeq"/>.
/// Canonical wire format: <see cref="InboxEntryCodec"/> (<c>autoorg.ingress.v1</c>).
/// </summary>
public sealed record InboxEntry(
    string Scope,
    OrgEnvelope Envelope,
    string LaneKey,
    long LaneSeq,
    InboxAdmissionInfo Admission,
    string ReceiptIdSha256,
    string Status = InboxStatus.Queued,
    int Attempts = 0,
    DateTimeOffset? NextAttemptAtUtc = null,
    string? Outcome = null,
    string? LastError = null,
    string? ExecutedPod = null,
    bool OutputsComplete = true,
    DateTimeOffset? HandedOffAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    DateTimeOffset? ExpiresAtUtc = null)
{
    public string EnvelopeId => Envelope.EnvelopeId;
}

/// <summary>
/// One org output (`emit … -> External`) recorded for receipts and synchronous responses. <see cref="RootEnvelopeId"/> is
/// the inbox entry whose cascade emitted it; only that entry's receipt returns it. Null when the emitting delivery had no
/// inbox root (a reaper or timer), so no receipt can claim it.
/// </summary>
public sealed record InboxOutput(
    string EnvelopeId,
    string CorrelationId,
    string Sender,
    string MsgType,
    IReadOnlyDictionary<string, object?> Payload,
    DateTimeOffset EmittedAtUtc,
    string? RootEnvelopeId = null)
{
    public static InboxOutput From(ExternalOutputEvent ev) => new(
        ev.EnvelopeId, ev.CorrelationId, ev.Sender, ev.MsgType, ev.Payload, InboxEntryCodec.Truncate(ev.Timestamp), ev.RootEnvelopeId);
}

/// <summary>An output and its place in its scope's feed (<see cref="IInboxStore.ListOutputsAfterAsync"/>).</summary>
public sealed record NumberedOutput(long Seq, InboxOutput Output);

/// <summary>
/// Part of a scope's feed, possibly fewer than asked for. <see cref="Next"/> is where to continue. <see cref="Truncated"/> says that outputs after the
/// requested place are gone, so the reader missed some. A reader of one kind isn't told about the others.
/// </summary>
public sealed record InboxOutputPage(IReadOnlyList<NumberedOutput> Outputs, long Next, bool HasMore, bool Truncated)
{
    /// <summary>A page ends once its outputs have this many characters, so that a few large ones can't fill a host's memory.</summary>
    public const long MaxLength = 1_000_000;
}

public sealed record InboxLimits(int MaxLaneDepth, int MaxDepth, bool ExactDepth = false);

public enum InboxAdmitDecision { Admitted, Duplicate, Conflict, LaneFull, ScopeFull }

/// <summary>Result of <see cref="IInboxStore.TryAdmitAsync"/>. <see cref="Entry"/> is the stored entry for Admitted/Duplicate/Conflict.</summary>
public sealed record InboxAdmitResult(InboxAdmitDecision Decision, InboxEntry? Entry, long LanePosition, long LaneDepth, long ScopeDepth);

/// <summary>A lease on the head of one lane. Every later transition is fenced on <c>(Owner, Epoch)</c>.</summary>
public sealed record InboxClaim(string Scope, string LaneKey, long Seq, string Owner, long Epoch, InboxEntry Entry);

/// <summary>Fenced transitions of a leased lane head (<see cref="IInboxStore.TransitionAsync"/>).</summary>
public abstract record InboxTransition
{
    /// <summary>Durable receiver point reached: the lane advances, the cascade continues outside the lane.</summary>
    public sealed record HandOff(string Outcome, string ExecutedPod) : InboxTransition;
    /// <summary>`lane_release = "completed"`: the whole cascade finished while the lane was held.</summary>
    public sealed record Complete(string Outcome, string ExecutedPod, TimeSpan Retention) : InboxTransition;
    /// <summary>Non-retryable failure; the lane advances.</summary>
    public sealed record Fail(string Outcome, string Error, TimeSpan Retention) : InboxTransition
    {
        public bool OutputsComplete { get; init; } = true;
    }
    /// <summary>Retryable failure; the head stays and keeps blocking its lane until <paramref name="NextAttemptAtUtc"/>.</summary>
    public sealed record Retry(DateTimeOffset NextAttemptAtUtc, string Error) : InboxTransition;
    /// <summary>Attempts exhausted. <paramref name="BlockLane"/> parks the lane until an admin requeues or deletes the entry.</summary>
    public sealed record Dead(string Error, bool BlockLane, TimeSpan Retention) : InboxTransition;
}

public sealed record InboxLaneDepth(string LaneKey, long Depth);

/// <summary><see cref="Lanes"/> counts stored lane records: non-empty lanes plus lanes parked behind a blocking dead head.</summary>
public sealed record InboxStats(long Depth, double OldestAgeSeconds, long HandedOff, long Dead, IReadOnlyList<InboxLaneDepth> TopLanes, long Lanes)
{
    public static readonly InboxStats Empty = new(0, 0, 0, 0, [], 0);
}

public sealed record InboxPage(IReadOnlyList<InboxEntry> Entries, string? NextCursor);

/// <summary>
/// Durable, receiver-centric inbox: admitted envelopes wait in FIFO lanes keyed by the receiver's serialization key,
/// and leased dispatchers take only the head of a lane. Ingress is the first producer; nothing in the contract is
/// ingress-specific. Lease-then-complete in every backend (an entry is never deleted on claim).
/// Store-specific details: <c>docs/persistence.md</c>, "Inbox store".
/// </summary>
public interface IFencedInboxStore : IInboxStore
{
    Task<InboxAdmitResult> TryAdmitToActiveScopeAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default);
    Task AppendOutputToActiveScopeAsync(string scope, InboxOutput output, CancellationToken ct = default);
    Task<int> RetireScopeAsync(string scope, CancellationToken ct = default);
}

public interface IInboxStore
{
    /// <summary>A store with this capability keeps a feed: <see cref="ListOutputsAfterAsync"/> works.</summary>
    const string OrderedOutputs = "ordered-outputs";

    /// <summary>For example <c>"durable;multi-writer;push-wakeup;fifo:strict"</c>.</summary>
    string Capabilities { get; }
    /// <summary>How often a dispatcher re-scans for ready lanes when no wakeup arrives (retry deadlines, missed notifies).</summary>
    TimeSpan SafetyReconcileInterval { get; }

    /// <summary>Atomic dedup by <c>(scope, envelopeId)</c> and body hash, exact lane depth, soft scope depth, then append to the lane tail.</summary>
    Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default);
    /// <summary>Leases up to <paramref name="max"/> ready lane heads, oldest-ready first, skipping heads addressed to <paramref name="excludedTargets"/>.</summary>
    Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default);
    /// <summary>Leases the head of one lane if it is ready and free (inline fast path).</summary>
    Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default);
    Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default);
    /// <summary>Applies <paramref name="transition"/> only while <paramref name="claim"/> still holds the lane (owner and epoch).</summary>
    Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default);
    /// <summary>Returns a still-held head to <c>queued</c> so another dispatcher can take it immediately (graceful shutdown).</summary>
    Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default);
    /// <summary>Idempotent <c>handed_off → completed</c> once the cascade drained (or a sweep gave up waiting).</summary>
    Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default);
    /// <summary>
    /// Heartbeat of the worker draining a <c>handed_off</c> entry's cascade: its <c>nextAttemptAtUtc</c> becomes the
    /// worker's lease deadline, and the handed-off sweep leaves the entry alone until that passes. False when not handed off.
    /// </summary>
    Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default);

    Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default);
    Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default);
    /// <summary>Zero-based position of an open entry in its lane (0 = head), or null when it is not open.</summary>
    Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default);
    Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default);
    Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default);

    /// <summary>Admin: <c>dead → queued</c>. A blocking head is retried in place; any other dead entry re-joins its lane's tail.</summary>
    Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default);
    /// <summary>Admin: <c>queued → cancelled</c>; only while queued.</summary>
    Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default);
    /// <summary>Admin: purges a terminal entry (unblocking its lane when it was the blocking head).</summary>
    Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default);

    /// <summary>Idempotent on <c>(scope, output.EnvelopeId)</c>.</summary>
    Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default);
    /// <summary>Outputs of one correlation emitted since <paramref name="since"/>, attributed or not; callers filter by root.</summary>
    Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default);

    /// <summary>
    /// Every output of a scope after a place in its feed, in the order they were stored, whichever work they came from. An
    /// output is never added behind a place that a reader has already been given. Null starts at the end: no outputs, only the place.
    /// Outputs stored before the store kept a feed aren't in it. <paramref name="msgType"/> leaves out the other kinds.
    /// </summary>
    Task<InboxOutputPage> ListOutputsAfterAsync(string scope, long? after, int limit, string? msgType = null, CancellationToken ct = default)
        => throw new NotSupportedException("This inbox store keeps no ordered feed of outputs.");

    /// <summary>
    /// Marks entries stuck in <c>handed_off</c> longer than <paramref name="olderThan"/>, whose cascade worker's lease
    /// (<see cref="RenewHandoffAsync"/>) expired or was never taken, completed with <c>outputsComplete = false</c>.
    /// </summary>
    Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default);
    /// <summary>Removes terminal entries past <c>expiresAt</c> (never a lane-blocking head) and outputs older than <paramref name="outputRetention"/>.</summary>
    Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default);

    /// <summary>
    /// Deleted org (control plane): open entries end <c>dead(org_deleted)</c>, then every entry, lane, output, and the
    /// scope secret are purged at once, so a later org with the same id starts empty. Returns how many open entries ended.
    /// </summary>
    Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default);

    /// <summary>Per-scope random secret used to derive receipt capabilities; created once and shared by every replica.</summary>
    Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default);

    /// <summary>Invokes <paramref name="onReady"/> with a scope whenever a lane in it may have become claimable.</summary>
    Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default);
}

/// <summary>Resolves the inbox store that follows `[actors]`, the same way <see cref="ReminderStoreFactory"/> does.</summary>
public static class InboxStoreFactory
{
    private static readonly ConcurrentDictionary<string, Func<ActorStoreBindingEntry, string?, IInboxStore>> Registry =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string backendName, Func<ActorStoreBindingEntry, string?, IInboxStore> factory)
        => Registry[backendName] = factory;

    public static IInboxStore Create(ActorStoreBindingEntry? binding, string? baseDirectory, TimeProvider? timeProvider = null)
        => Create(binding, baseDirectory, timeProvider, null);

    public static IInboxStore Create(ActorStoreBindingEntry? binding, string? baseDirectory, TimeProvider? timeProvider, RuntimeProviders? plugins)
    {
        EnsureSupported(binding, plugins);
        if (binding is null || string.Equals(binding.Backend, "in_memory", StringComparison.OrdinalIgnoreCase))
            return new InMemoryInboxStore(timeProvider);
        if (plugins?.Inbox.GetValueOrDefault(binding.Backend) is { } scoped)
            return scoped(binding, baseDirectory, timeProvider);
        if (Registry.TryGetValue(binding.Backend, out var factory))
            return factory(binding, baseDirectory);
        var rel = string.IsNullOrWhiteSpace(binding.Path) ? "data/actors" : binding.Path;
        var root = baseDirectory ?? Directory.GetCurrentDirectory();
        var actorDir = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
        return new JsonDirInboxStore(Path.Combine(actorDir, "_inbox"), timeProvider);
    }

    /// <summary>True when `[actors]` names a backend with an inbox store (built in, or registered by a persistence package).</summary>
    public static bool IsSupported(ActorStoreBindingEntry? binding)
        => IsSupported(binding, null);

    public static bool IsSupported(ActorStoreBindingEntry? binding, RuntimeProviders? plugins)
        => binding is null
            || string.Equals(binding.Backend, "in_memory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(binding.Backend, "json_dir", StringComparison.OrdinalIgnoreCase)
            || plugins?.Inbox.ContainsKey(binding.Backend) == true
            || Registry.ContainsKey(binding.Backend);

    /// <summary>Fails fast, before any store is opened, when `[actors]` names a backend without an inbox store.</summary>
    public static void EnsureSupported(ActorStoreBindingEntry? binding)
        => EnsureSupported(binding, null);

    public static void EnsureSupported(ActorStoreBindingEntry? binding, RuntimeProviders? plugins)
    {
        if (IsSupported(binding, plugins)) return;
        throw new NotSupportedException(
            $"[ingress] inbox = \"on\" needs an inbox store for [actors] backend '{binding!.Backend}', and none is registered. " +
            "Built-in backends: in_memory, json_dir, postgres, azure_table, cosmos (register their persistence package). " +
            "Set [ingress] inbox = \"off\" to use the synchronous path.");
    }

    /// <summary>
    /// Whether the durable inbox runs for this `[ingress]` binding (null = defaults, which is <c>inbox = "auto"</c>).
    /// <c>"auto"</c> follows `[actors]` and falls back to the synchronous path, with a warning, only for a plugin actor
    /// store that has no inbox store; <c>"on"</c> fails fast instead.
    /// </summary>
    public static bool IsEnabled(IngressBindingEntry? ingress, ActorStoreBindingEntry? actors, Action<string>? warn = null)
        => IsEnabled(ingress, actors, warn, null);

    public static bool IsEnabled(IngressBindingEntry? ingress, ActorStoreBindingEntry? actors, Action<string>? warn, RuntimeProviders? plugins)
    {
        var b = ingress ?? IngressBindingEntry.Default;
        if (!b.InboxEnabled) return false;
        if (b.Inbox == "on") EnsureSupported(actors, plugins);
        else if (!IsSupported(actors, plugins))
        {
            (warn ?? Console.Error.WriteLine)(
                $"[ingress] inbox = \"auto\": [actors] backend '{actors!.Backend}' has no inbox store; using the synchronous ingress path.");
            return false;
        }
        return true;
    }
}

/// <summary>Canonical <c>autoorg.ingress.v1</c> JSON for <see cref="InboxEntry"/>. An unknown schema version is an error.</summary>
public static class InboxEntryCodec
{
    public const string Schema = "autoorg.ingress.v1";
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>Inbox timestamps carry millisecond precision in every runtime.</summary>
    public static DateTimeOffset Truncate(DateTimeOffset t)
    {
        var utc = t.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    public static string FormatTimestamp(DateTimeOffset t) => Truncate(t).UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestamp(string s)
        => Truncate(DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));

    /// <summary>
    /// Canonical text keeps non-ASCII and HTML-sensitive characters as they are (<see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/>,
    /// Python <c>_write_json(relaxed=True)</c>), so stored entries stay close to the size of the admitted body. Nothing hashes this text.
    /// </summary>
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonWriterOptions RelaxedWriter = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Serialize(InboxEntry e)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, RelaxedWriter))
        {
            w.WriteStartObject();
            w.WriteString("schema", Schema);
            w.WriteString("scope", e.Scope);
            w.WritePropertyName("envelope");
            WriteEnvelope(w, e.Envelope);
            w.WriteStartObject("lane");
            w.WriteString("key", e.LaneKey);
            w.WriteNumber("seq", e.LaneSeq);
            w.WriteEndObject();
            w.WriteStartObject("admission");
            w.WriteString("admittedAtUtc", FormatTimestamp(e.Admission.AdmittedAtUtc));
            w.WriteString("ingressPod", e.Admission.IngressPod);
            w.WriteString("bodySha256", e.Admission.BodySha256);
            w.WriteString("lawSha256", e.Admission.LawSha256);
            w.WriteString("contractSha256", e.Admission.ContractSha256);
            w.WriteNumber("generation", e.Admission.Generation);
            WriteNullableString(w, "traceparent", e.Admission.Traceparent);
            w.WriteString("authenticated", e.Admission.Authenticated);
            w.WriteString("responseMode", e.Admission.ResponseMode);
            w.WriteEndObject();
            w.WriteString("receiptIdSha256", e.ReceiptIdSha256);
            w.WriteString("status", e.Status);
            w.WriteNumber("attempts", e.Attempts);
            WriteNullableString(w, "nextAttemptAtUtc", Ts(e.NextAttemptAtUtc));
            WriteNullableString(w, "outcome", e.Outcome);
            WriteNullableString(w, "lastError", e.LastError);
            WriteNullableString(w, "executedPod", e.ExecutedPod);
            w.WriteBoolean("outputsComplete", e.OutputsComplete);
            WriteNullableString(w, "handedOffAtUtc", Ts(e.HandedOffAtUtc));
            WriteNullableString(w, "completedAtUtc", Ts(e.CompletedAtUtc));
            WriteNullableString(w, "expiresAtUtc", Ts(e.ExpiresAtUtc));
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SerializePayload(IReadOnlyDictionary<string, object?> payload)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var w = new Utf8JsonWriter(buffer, RelaxedWriter))
            WritePayload(w, payload);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string EnvelopeSha256(OrgEnvelope envelope)
    {
        // Use the inbox wire shape (including whole-valued floats), not CLR property names.
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, RelaxedWriter))
            WriteEnvelope(writer, envelope);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return CanonicalJson.Sha256(document.RootElement);
    }

    private static void WriteEnvelope(Utf8JsonWriter w, OrgEnvelope e)
    {
        w.WriteStartObject();
        w.WriteString("envelopeId", e.EnvelopeId);
        w.WriteString("correlationId", e.CorrelationId);
        w.WriteString("sender", e.Sender);
        w.WriteString("target", e.Target);
        w.WriteString("msgType", e.MsgType);
        w.WritePropertyName("payload");
        WritePayload(w, e.Payload);
        if (e.RootEnvelopeId is not null) w.WriteString("rootEnvelopeId", e.RootEnvelopeId);
        w.WriteEndObject();
    }

    private static void WritePayload(Utf8JsonWriter w, IReadOnlyDictionary<string, object?> payload)
    {
        w.WriteStartObject();
        foreach (var (k, v) in payload)
        {
            w.WritePropertyName(k);
            WriteValue(w, v);
        }
        w.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteNumberValue(l); break;
            case double d: WriteFloat(w, d); break;
            case float f: WriteFloat(w, f); break;
            case decimal m: WriteFloat(w, (double)m); break;
            case JsonElement je: je.WriteTo(w); break;
            case JsonNode n: n.WriteTo(w, Relaxed); break;
            case IReadOnlyDictionary<string, object?> map: WritePayload(w, map); break;
            case IDictionary<string, object?> dict:
                w.WriteStartObject();
                foreach (var kv in dict) { w.WritePropertyName(kv.Key); WriteValue(w, kv.Value); }
                w.WriteEndObject();
                break;
            case ISet<string> set:
                // Python's to_json_value sorts set members by Unicode scalar, not UTF-16 code unit.
                w.WriteStartArray();
                foreach (var member in set.OrderBy(s => Encoding.UTF8.GetBytes(s),
                    Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b))))
                    w.WriteStringValue(member);
                w.WriteEndArray();
                break;
            case System.Collections.IEnumerable seq:
                w.WriteStartArray();
                foreach (var item in seq) WriteValue(w, item);
                w.WriteEndArray();
                break;
            default:
                JsonSerializer.Serialize(w, v, v.GetType(), Relaxed);
                break;
        }
    }

    private static void WriteFloat(Utf8JsonWriter w, double d)
    {
        if (!double.IsFinite(d))
        {
            w.WriteStringValue(d.ToString("R", CultureInfo.InvariantCulture));
            return;
        }
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E')) text += ".0";
        w.WriteRawValue(text, skipInputValidation: true);
    }

    private static void WriteNullableString(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    public static Dictionary<string, object?> ParsePayload(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(x => x.Name, x => UnwrapValue(x.Value), StringComparer.Ordinal);
    }

    public static JsonObject ToJson(InboxEntry e) => new()
    {
        ["schema"] = Schema,
        ["scope"] = e.Scope,
        ["envelope"] = EnvelopeToJson(e.Envelope),
        ["lane"] = new JsonObject { ["key"] = e.LaneKey, ["seq"] = e.LaneSeq },
        ["admission"] = new JsonObject
        {
            ["admittedAtUtc"] = FormatTimestamp(e.Admission.AdmittedAtUtc),
            ["ingressPod"] = e.Admission.IngressPod,
            ["bodySha256"] = e.Admission.BodySha256,
            ["lawSha256"] = e.Admission.LawSha256,
            ["contractSha256"] = e.Admission.ContractSha256,
            ["generation"] = e.Admission.Generation,
            ["traceparent"] = e.Admission.Traceparent,
            ["authenticated"] = e.Admission.Authenticated,
            ["responseMode"] = e.Admission.ResponseMode
        },
        ["receiptIdSha256"] = e.ReceiptIdSha256,
        ["status"] = e.Status,
        ["attempts"] = e.Attempts,
        ["nextAttemptAtUtc"] = Ts(e.NextAttemptAtUtc),
        ["outcome"] = e.Outcome,
        ["lastError"] = e.LastError,
        ["executedPod"] = e.ExecutedPod,
        ["outputsComplete"] = e.OutputsComplete,
        ["handedOffAtUtc"] = Ts(e.HandedOffAtUtc),
        ["completedAtUtc"] = Ts(e.CompletedAtUtc),
        ["expiresAtUtc"] = Ts(e.ExpiresAtUtc)
    };

    private static JsonObject EnvelopeToJson(OrgEnvelope e)
    {
        var obj = new JsonObject
        {
            ["envelopeId"] = e.EnvelopeId,
            ["correlationId"] = e.CorrelationId,
            ["sender"] = e.Sender,
            ["target"] = e.Target,
            ["msgType"] = e.MsgType,
            ["payload"] = PayloadToJson(e.Payload)
        };
        if (e.RootEnvelopeId is not null) obj["rootEnvelopeId"] = e.RootEnvelopeId;
        return obj;
    }

    private static string? Ts(DateTimeOffset? t) => t is { } v ? FormatTimestamp(v) : null;

    public static InboxEntry Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Parse(doc.RootElement);
    }

    public static InboxEntry Parse(JsonElement root)
    {
        var schema = root.TryGetProperty("schema", out var s) ? s.GetString() : null;
        if (!string.Equals(schema, Schema, StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported inbox entry schema '{schema}'. Expected '{Schema}'.");
        var env = root.GetProperty("envelope");
        var lane = root.GetProperty("lane");
        var adm = root.GetProperty("admission");
        var payload = env.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object
            ? p.EnumerateObject().ToDictionary(x => x.Name, x => UnwrapValue(x.Value), StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        return new InboxEntry(
            Scope: root.GetProperty("scope").GetString()!,
            Envelope: new OrgEnvelope(
                Str(env, "envelopeId")!, Str(env, "correlationId")!, Str(env, "sender")!, Str(env, "target")!, Str(env, "msgType")!, payload,
                Str(env, "rootEnvelopeId")),
            LaneKey: lane.GetProperty("key").GetString()!,
            LaneSeq: lane.GetProperty("seq").GetInt64(),
            Admission: new InboxAdmissionInfo(
                AdmittedAtUtc: ParseTimestamp(Str(adm, "admittedAtUtc")!),
                IngressPod: Str(adm, "ingressPod") ?? "",
                BodySha256: Str(adm, "bodySha256") ?? "",
                LawSha256: Str(adm, "lawSha256") ?? "",
                ContractSha256: Str(adm, "contractSha256") ?? "",
                Generation: adm.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt64() : 0,
                Traceparent: Str(adm, "traceparent"),
                Authenticated: Str(adm, "authenticated") ?? "none",
                ResponseMode: Str(adm, "responseMode") ?? "sync"),
            ReceiptIdSha256: Str(root, "receiptIdSha256") ?? "",
            Status: Str(root, "status") ?? InboxStatus.Queued,
            Attempts: root.TryGetProperty("attempts", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt32() : 0,
            NextAttemptAtUtc: OptTs(root, "nextAttemptAtUtc"),
            Outcome: Str(root, "outcome"),
            LastError: Str(root, "lastError"),
            ExecutedPod: Str(root, "executedPod"),
            OutputsComplete: !root.TryGetProperty("outputsComplete", out var oc) || oc.ValueKind != JsonValueKind.False,
            HandedOffAtUtc: OptTs(root, "handedOffAtUtc"),
            CompletedAtUtc: OptTs(root, "completedAtUtc"),
            ExpiresAtUtc: OptTs(root, "expiresAtUtc"));
    }

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? OptTs(JsonElement el, string name)
        => Str(el, name) is { } s ? ParseTimestamp(s) : null;

    /// <summary>
    /// Payload values keep their JSON type: integers stay integers and floating-point values always carry a fraction or
    /// exponent (<c>1.0</c>, not <c>1</c>), so a stored payload reads back with the same CLR types the host admitted.
    /// </summary>
    public static JsonObject PayloadToJson(IReadOnlyDictionary<string, object?> payload)
    {
        var o = new JsonObject();
        foreach (var (k, v) in payload) o[k] = ValueToJson(v);
        return o;
    }

    private static JsonNode? ValueToJson(object? v) => v switch
    {
        null => null,
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => FloatNode(d),
        float f => FloatNode(f),
        decimal m => FloatNode((double)m),
        JsonElement je => JsonNode.Parse(je.GetRawText()),
        JsonNode n => n.DeepClone(),
        IReadOnlyDictionary<string, object?> map => PayloadToJson(map),
        IDictionary<string, object?> dict => PayloadToJson(dict.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)),
        System.Collections.IEnumerable seq => new JsonArray(seq.Cast<object?>().Select(ValueToJson).ToArray()),
        _ => JsonSerializer.SerializeToNode(v)
    };

    private static JsonNode FloatNode(double d)
    {
        if (!double.IsFinite(d)) return JsonValue.Create(d.ToString("R", CultureInfo.InvariantCulture));
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E')) text += ".0";
        return JsonNode.Parse(text)!;
    }

    public static object? UnwrapValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt32(out var i) ? i : el.TryGetInt64(out var l) ? (object)l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array => el.EnumerateArray().Select(UnwrapValue).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => UnwrapValue(p.Value), StringComparer.Ordinal),
        _ => el.GetRawText()
    };

    public static string SerializeOutput(InboxOutput o)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer, RelaxedWriter))
        {
            w.WriteStartObject();
            w.WriteString("envelopeId", o.EnvelopeId);
            w.WriteString("correlationId", o.CorrelationId);
            w.WriteString("sender", o.Sender);
            w.WriteString("msgType", o.MsgType);
            w.WritePropertyName("payload");
            WritePayload(w, o.Payload);
            w.WriteString("emittedAtUtc", FormatTimestamp(o.EmittedAtUtc));
            WriteNullableString(w, "rootEnvelopeId", o.RootEnvelopeId);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static InboxOutput ParseOutput(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new InboxOutput(
            Str(r, "envelopeId")!, Str(r, "correlationId")!, Str(r, "sender")!, Str(r, "msgType")!,
            r.GetProperty("payload").EnumerateObject().ToDictionary(x => x.Name, x => UnwrapValue(x.Value), StringComparer.Ordinal),
            ParseTimestamp(Str(r, "emittedAtUtc")!),
            Str(r, "rootEnvelopeId"));
    }

    public static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    public static string Sha256Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
}
