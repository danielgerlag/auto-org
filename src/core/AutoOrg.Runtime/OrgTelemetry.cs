using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// Built-in zero-dependency W3C OpenTelemetry ActivitySource for auto-org runtime spans:
/// `org.turn`, `org.judge`, `org.agent`, `org.outbox`, `org.role_task`.
/// Wire any OTel SDK exporter (or `AutoOrg.Telemetry.Otlp`) to subscribe to `ActivitySourceName`.
/// Ingress metrics (`aorg.ingress.*`) are published on the `Meter` named <see cref="MeterName"/>.
/// </summary>
public static class OrgTelemetry
{
    public const string ActivitySourceName = "AutoOrg.Runtime";
    public static readonly ActivitySource Source = new(ActivitySourceName, "0.1.0");

    /// <summary>Starts the `org.turn` span of a stateful actor turn. The caller sets `org.outcome` and disposes it after the commit.</summary>
    public static Activity? StartTurn(string orgName, string lawSha256, string actorName, string key, OrgEnvelope env)
    {
        var activity = Source.StartActivity("org.turn");
        activity?.SetTag("org.name", orgName);
        activity?.SetTag("org.law_sha256", lawSha256);
        activity?.SetTag("org.actor", actorName);
        activity?.SetTag("org.key", key);
        activity?.SetTag("org.correlation_id", env.CorrelationId);
        activity?.SetTag("org.envelope_id", env.EnvelopeId);
        activity?.SetTag("org.msg_type", env.MsgType);
        activity?.SetTag("org.sender", env.Sender);
        return activity;
    }

    public const string MeterName = "AutoOrg.Runtime";
    public static readonly Meter Meter = new(MeterName, "0.1.0");
    internal static readonly Counter<long> IngressAdmitted =
        Meter.CreateCounter<long>("aorg.ingress.admitted", description: "Public ingress requests admitted.");
    internal static readonly Counter<long> IngressRejected =
        Meter.CreateCounter<long>("aorg.ingress.rejected", description: "Public ingress requests rejected with 429, by reason.");
    internal static readonly UpDownCounter<long> IngressInflight =
        Meter.CreateUpDownCounter<long>("aorg.ingress.inflight", description: "Public ingress requests currently executing.");
    internal static readonly Histogram<double> IngressQueueWait =
        Meter.CreateHistogram<double>("aorg.ingress.queue_wait", unit: "s", description: "Inbox: admission to first claim.");
    internal static readonly Histogram<double> IngressHandoffLatency =
        Meter.CreateHistogram<double>("aorg.ingress.handoff_latency", unit: "s", description: "Inbox: claim to durable receiver point.");
    internal static readonly Histogram<double> IngressEndToEnd =
        Meter.CreateHistogram<double>("aorg.ingress.end_to_end", unit: "s", description: "Inbox: admission to completed.");
    internal static readonly Counter<long> IngressAttempts =
        Meter.CreateCounter<long>("aorg.ingress.attempts", description: "Inbox: dispatch attempts (claims).");
    internal static readonly Counter<long> IngressDeadLettered =
        Meter.CreateCounter<long>("aorg.ingress.dead_lettered", description: "Inbox: entries dead-lettered after max_attempts.");
    internal static readonly Counter<long> IngressLeaseLost =
        Meter.CreateCounter<long>("aorg.ingress.lease_lost", description: "Inbox: lane leases lost to another dispatcher.");
    internal static readonly Counter<long> DeliveryDeferred =
        Meter.CreateCounter<long>("aorg.delivery.deferred", description: "Outbox: batches checkpointed and deferred on receiver contention.");
    internal static readonly Counter<long> DeliveryRetries =
        Meter.CreateCounter<long>("aorg.delivery.retries", description: "Outbox: deferred batch retry executions.");
    internal static readonly Counter<long> DeliveryMaxHopsExceeded =
        Meter.CreateCounter<long>("aorg.delivery.max_hops_exceeded", description: "Outbox: internal emits stopped by [delivery].max_hops.");
    public static readonly Counter<long> DeliveryDroppedUnknownTarget =
        Meter.CreateCounter<long>("aorg.delivery.dropped_unknown_target", description: "Internal emits dropped because the target does not exist.");
    public static readonly Counter<long> DeliveryBatchLate =
        Meter.CreateCounter<long>("aorg.delivery.batch_late", description: "How often an outbox delivery became late: it kept failing until the first warning, and is still retried.");
    public static readonly Counter<long> DeliveryBatchDeadLettered =
        Meter.CreateCounter<long>("aorg.delivery.batch_dead_lettered", description: "Outbox batches parked as dead after permanent failure or max attempts.");

    public static readonly Histogram<double> DeliveryReceiverWait =
        Meter.CreateHistogram<double>("aorg.delivery.receiver_wait", unit: "s",
            description: "Time a hop waits for the receiver's actor or thread lock.");
    public static readonly Histogram<double> DeliveryLeaseHold =
        Meter.CreateHistogram<double>("aorg.delivery.lease_hold", unit: "s",
            description: "Duration an outbox batch delivery lease is held.");
    public static readonly Histogram<double> DeliveryEffectLatency =
        Meter.CreateHistogram<double>("aorg.delivery.effect_latency", unit: "s",
            description: "Duration of an outbox effect execution, by effect kind.");
    public static readonly Counter<long> OutboxRecovered =
        Meter.CreateCounter<long>("aorg.outbox.recovered",
            description: "Outbox batches recovered, by reason (reaper, startup, lease_lost).");
    public static readonly UpDownCounter<long> DeliveryWaiters =
        Meter.CreateUpDownCounter<long>("aorg.delivery.waiters",
            description: "Current actor/thread lock waiters per pod.");
    public static readonly Counter<long> AgentReruns =
        Meter.CreateCounter<long>("aorg.agent.reruns",
            description: "Agent runs whose inbound envelope id was already run on this pod.");
    public static readonly Histogram<double> ClusterForwardLatency =
        Meter.CreateHistogram<double>("aorg.cluster.forward_latency", unit: "s",
            description: "Rendezvous cluster forward HTTP attempt duration.");
    public static readonly Counter<long> ClusterForwardTimeouts =
        Meter.CreateCounter<long>("aorg.cluster.forward_timeouts",
            description: "Rendezvous cluster forward HTTP attempts that timed out.");
    public static readonly Histogram<long> CascadeDepth =
        Meter.CreateHistogram<long>("aorg.cascade.depth",
            description: "Maximum hop depth reached by a delivery cascade.");
    public static readonly Histogram<double> DbPoolWait =
        Meter.CreateHistogram<double>("aorg.db.pool_wait", unit: "s",
            description: "Time waiting to acquire a PostgreSQL connection from the pool.");
    public static readonly Histogram<double> DbLockWait =
        Meter.CreateHistogram<double>("aorg.db.lock_wait", unit: "s",
            description: "PostgreSQL advisory lock acquisition time, including connection admission.");
    public static readonly Histogram<double> DbLockHold =
        Meter.CreateHistogram<double>("aorg.db.lock_hold", unit: "s",
            description: "PostgreSQL advisory lock lifetime from acquisition through release.");
    public static readonly Counter<long> OrleansFlushFailures =
        Meter.CreateCounter<long>("aorg.orleans.flush_failures",
            description: "Orleans grain outbox flush failures.");

    private static readonly List<WeakReference<IOutboxStatsSource>> OutboxSources = [];

    public static void RegisterOutboxStatsSource(IOutboxStatsSource source)
    {
        lock (OutboxSources) OutboxSources.Add(new WeakReference<IOutboxStatsSource>(source));
    }

    private static IEnumerable<Measurement<T>> ObserveOutbox<T>(Func<IOutboxStatsSource, Measurement<T>> read) where T : struct
    {
        var list = new List<Measurement<T>>();
        lock (OutboxSources)
        {
            OutboxSources.RemoveAll(w => !w.TryGetTarget(out var s) || s.IsDisposed);
            foreach (var w in OutboxSources)
                if (w.TryGetTarget(out var s)) list.Add(read(s));
        }
        return list;
    }

    static OrgTelemetry()
    {
        Meter.CreateObservableGauge("aorg.ingress.sync_waiters", IngressAdmissionController.ObserveSyncWaiters,
            description: "Public ingress roots waiting on a per-key lock.");
        Meter.CreateObservableGauge("aorg.ingress.depth", IngressInbox.ObserveDepth,
            description: "Inbox: queued and leased entries per scope.");
        Meter.CreateObservableGauge("aorg.ingress.oldest_age_seconds", IngressInbox.ObserveOldestAge, unit: "s",
            description: "Inbox: age of the oldest queued or leased entry per scope.");
        Meter.CreateObservableGauge("aorg.outbox.pending",
            () => ObserveOutbox(s => new Measurement<long>(s.CachedOutboxStats.PendingBatches, new KeyValuePair<string, object?>("org.name", s.OrgName))),
            description: "Pending outbox batches awaiting delivery.");
        Meter.CreateObservableGauge("aorg.outbox.oldest_pending_age_seconds",
            () => ObserveOutbox(s => new Measurement<double>(s.CachedOutboxStats.OldestPendingAgeSeconds, new KeyValuePair<string, object?>("org.name", s.OrgName))),
            unit: "s",
            description: "Age of the oldest pending outbox batch.");
    }
}

/// <summary>
/// Thread-safe append-only JSONL flight trace recorder producing files directly compatible
/// with `aorg replay &lt;bundle.orgir.json&gt; &lt;trace.jsonl&gt;` for deterministic offline replay.
/// </summary>
public sealed class JsonlReplayRecorder
{
    private readonly string _path;
    private readonly object _lock = new();

    public string FilePath => _path;

    public JsonlReplayRecorder(string filePath)
    {
        _path = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public void RecordActorTurn(OrgEnvelope env, IReadOnlyList<object?> effectResults)
    {
        var line = JsonSerializer.Serialize(new
        {
            envelopeId = env.EnvelopeId,
            correlationId = env.CorrelationId,
            sender = env.Sender,
            target = env.Target,
            msgType = env.MsgType,
            payload = env.Payload,
            effectResults
        });
        lock (_lock)
        {
            File.AppendAllText(_path, line + Environment.NewLine);
        }
    }
}
