using System.Diagnostics;
using System.Diagnostics.Metrics;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>A public ingress request was shed by `[ingress]` admission control. Hosts reply `429` with `Retry-After`.</summary>
public sealed class IngressBackpressureException(string code, int retryAfterSeconds, string message) : Exception(message)
{
    public const string IngressSaturated = "ingress_saturated";
    public const string KeySaturated = "key_saturated";

    public string Code { get; } = code;
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>
/// Synchronous-path admission control for one org scope in one process (`[ingress] max_inflight`, `max_waiters_per_key`).
/// Hosts call <see cref="Admit"/> for each public ingress request; the engine calls <see cref="EnterKeyWait"/> before a
/// public ingress root waits on a per-key lock. Only public ingress roots are counted.
/// </summary>
public sealed class IngressAdmissionController
{
    public const int MinRetryAfterSeconds = 1;
    public const int MaxRetryAfterSeconds = 300;
    private const double EwmaAlpha = 0.2;

    private static readonly List<WeakReference<IngressAdmissionController>> Live = [];

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _keyWaiters = new(StringComparer.Ordinal);
    private readonly KeyValuePair<string, object?> _orgTag;
    private int _inflight;
    private int _syncWaiters;
    private double? _ewmaSeconds;

    public string OrgName { get; }
    public int MaxInflight { get; }
    public int MaxWaitersPerKey { get; }
    public int Inflight { get { lock (_gate) return _inflight; } }
    public int SyncWaiters { get { lock (_gate) return _syncWaiters; } }

    public IngressAdmissionController(string orgName, IngressBindingEntry? binding = null)
    {
        OrgName = orgName;
        MaxInflight = Math.Max(0, binding?.MaxInflight ?? 0);
        MaxWaitersPerKey = Math.Max(0, binding?.MaxWaitersPerKey ?? 0);
        _orgTag = new("org.name", orgName);
        lock (Live) Live.Add(new WeakReference<IngressAdmissionController>(this));
    }

    /// <summary>`ceil(waiters × ewma)` clamped to [1, 300] s; 1 s before any sample.</summary>
    public static int ComputeRetryAfterSeconds(double? ewmaSeconds, int waiters = 1)
    {
        if (ewmaSeconds is not { } ewma || !double.IsFinite(ewma)) return MinRetryAfterSeconds;
        var raw = Math.Ceiling(Math.Max(1, waiters) * ewma);
        return (int)Math.Clamp(raw, MinRetryAfterSeconds, MaxRetryAfterSeconds);
    }

    /// <summary>Admits one public ingress request or throws <see cref="IngressBackpressureException"/>. Dispose the lease when the request's work ends.</summary>
    public IDisposable Admit()
    {
        lock (_gate)
        {
            if (MaxInflight > 0 && _inflight >= MaxInflight)
                throw Reject(IngressBackpressureException.IngressSaturated, ComputeRetryAfterSeconds(_ewmaSeconds),
                    $"Ingress is saturated ({_inflight} of {MaxInflight} requests in flight).");
            _inflight++;
        }
        OrgTelemetry.IngressAdmitted.Add(1, _orgTag);
        OrgTelemetry.IngressInflight.Add(1, _orgTag);
        return new Lease(this);
    }

    /// <summary>
    /// Registers a public ingress root about to wait on the per-key lock <paramref name="lockKey"/>. Returns null when
    /// the lock is free; throws <see cref="IngressBackpressureException"/> when the key already has the maximum waiters.
    /// </summary>
    public IDisposable? EnterKeyWait(string lockKey, bool lockBusy)
    {
        if (!lockBusy) return null;
        lock (_gate)
        {
            _keyWaiters.TryGetValue(lockKey, out var waiters);
            if (MaxWaitersPerKey > 0 && waiters >= MaxWaitersPerKey)
                throw Reject(IngressBackpressureException.KeySaturated, ComputeRetryAfterSeconds(_ewmaSeconds, waiters),
                    $"Too many requests are waiting for the same key ({waiters} of {MaxWaitersPerKey}).");
            _keyWaiters[lockKey] = waiters + 1;
            _syncWaiters++;
        }
        return new KeyWaiter(this, lockKey);
    }

    private IngressBackpressureException Reject(string code, int retryAfterSeconds, string message)
    {
        OrgTelemetry.IngressRejected.Add(1, _orgTag, new KeyValuePair<string, object?>("reason", code));
        return new IngressBackpressureException(code, retryAfterSeconds, message);
    }

    private void Release(TimeSpan elapsed)
    {
        lock (_gate)
        {
            _inflight--;
            var sample = elapsed.TotalSeconds;
            _ewmaSeconds = _ewmaSeconds is { } prev ? prev + EwmaAlpha * (sample - prev) : sample;
        }
        OrgTelemetry.IngressInflight.Add(-1, _orgTag);
    }

    private void LeaveKeyWait(string lockKey)
    {
        lock (_gate)
        {
            _syncWaiters--;
            if (_keyWaiters.TryGetValue(lockKey, out var waiters) && waiters > 1) _keyWaiters[lockKey] = waiters - 1;
            else _keyWaiters.Remove(lockKey);
        }
    }

    internal static IEnumerable<Measurement<int>> ObserveSyncWaiters()
    {
        var measurements = new List<Measurement<int>>();
        lock (Live)
        {
            Live.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var w in Live)
                if (w.TryGetTarget(out var c))
                    measurements.Add(new Measurement<int>(c.SyncWaiters, c._orgTag));
        }
        return measurements;
    }

    private sealed class Lease(IngressAdmissionController owner) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(Stopwatch.GetElapsedTime(_started));
        }
    }

    private sealed class KeyWaiter(IngressAdmissionController owner, string lockKey) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.LeaveKeyWait(lockKey);
        }
    }
}
