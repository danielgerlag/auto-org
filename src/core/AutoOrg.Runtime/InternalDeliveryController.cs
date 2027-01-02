using System.Collections.Concurrent;
using System.Diagnostics;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// Internal signal thrown during an outbox flush when a receiver permit or per-key lock is not
/// available within `[delivery].receiver_wait_ms` or `[delivery].max_waiters_per_key`.
/// Caught by the batch deliverer to checkpoint `delivered_through`, release the lease, and defer.
/// </summary>
public sealed class DeliveryDeferredException(string reason) : Exception($"Internal delivery deferred: {reason}")
{
    public string Reason { get; } = reason;
}

/// <summary>
/// Async permit gate with strict priority for deferred retries (aging) over fresh work,
/// optional waiter cap, and optional bounded wait time. Zero async overhead when uncontended.
/// </summary>
public sealed class PriorityPermitGate
{
    private readonly object _gate = new();
    private readonly LinkedList<Waiter> _retryWaiters = new();
    private readonly LinkedList<Waiter> _freshWaiters = new();
    private int _available;

    public int MaxPermits { get; }

    public PriorityPermitGate(int maxPermits)
    {
        if (maxPermits < 1) throw new ArgumentOutOfRangeException(nameof(maxPermits));
        MaxPermits = maxPermits;
        _available = maxPermits;
    }

    public bool IsBusy
    {
        get { lock (_gate) return _available == 0; }
    }

    public int WaiterCount
    {
        get { lock (_gate) return _retryWaiters.Count + _freshWaiters.Count; }
    }

    public int InUseCount
    {
        get { lock (_gate) return MaxPermits - _available; }
    }

    public ValueTask<IDisposable> AcquireUnboundedAsync(bool isRetry, CancellationToken ct)
    {
        var task = TryAcquireAsync(isRetry, waitMs: null, maxWaiters: 0, TimeProvider.System, ct);
        if (task.IsCompletedSuccessfully)
            return ValueTask.FromResult(task.Result!);
        return AwaitNonNullAsync(task);

        static async ValueTask<IDisposable> AwaitNonNullAsync(ValueTask<IDisposable?> inner)
            => (await inner.ConfigureAwait(false))!;
    }

    public ValueTask<IDisposable?> TryAcquireAsync(
        bool isRetry, int? waitMs, int maxWaiters, TimeProvider timeProvider, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiter waiter;
        LinkedListNode<Waiter> node;
        lock (_gate)
        {
            if (_available > 0 && (isRetry || _retryWaiters.Count == 0))
            {
                _available--;
                return ValueTask.FromResult<IDisposable?>(new Permit(this));
            }
            if (maxWaiters > 0 && (_retryWaiters.Count + _freshWaiters.Count) >= maxWaiters)
                return ValueTask.FromResult<IDisposable?>(null);
            if (waitMs == 0)
                return ValueTask.FromResult<IDisposable?>(null);

            waiter = new Waiter();
            node = (isRetry ? _retryWaiters : _freshWaiters).AddLast(waiter);
        }
        return WaitForPermitAsync(waiter, node, isRetry, waitMs, timeProvider, ct);
    }

    private async ValueTask<IDisposable?> WaitForPermitAsync(
        Waiter waiter, LinkedListNode<Waiter> node, bool isRetry, int? waitMs, TimeProvider timeProvider, CancellationToken ct)
    {
        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? linkedCts = null;
        CancellationToken waitToken = ct;
        if (waitMs is int ms && ms > 0)
        {
            timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(ms), timeProvider);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            waitToken = linkedCts.Token;
        }
        try
        {
            using var reg = waitToken.Register(static state =>
            {
                var w = (Waiter)state!;
                w.Tcs.TrySetResult(false);
            }, waiter);

            bool granted = await waiter.Tcs.Task.ConfigureAwait(false);
            if (granted) return new Permit(this);

            lock (_gate)
            {
                waiter.Cancelled = true;
                var list = isRetry ? _retryWaiters : _freshWaiters;
                if (node.List == list) list.Remove(node);
            }
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
        }
    }

    private void Release()
    {
        Waiter? next = null;
        lock (_gate)
        {
            next = DequeueLive(_retryWaiters) ?? DequeueLive(_freshWaiters);
            if (next is null)
            {
                _available++;
                return;
            }
            next.Granted = true;
        }
        if (!next.Tcs.TrySetResult(true))
        {
            // Waiter already timed out or cancelled before seeing the grant; pass permit onward.
            Release();
        }
    }

    private static Waiter? DequeueLive(LinkedList<Waiter> list)
    {
        while (list.First is { } first)
        {
            list.RemoveFirst();
            if (!first.Value.Cancelled)
                return first.Value;
        }
        return null;
    }

    private sealed class Waiter
    {
        public TaskCompletionSource<bool> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled;
        public bool Granted;
    }

    private sealed class Permit(PriorityPermitGate owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release();
        }
    }
}

/// <summary>
/// Manages non-blocking, checkpointed flow control for internal outbox delivery:
/// per-target concurrency permits, per-key locks with waiter caps and retry aging,
/// separate concurrency pools for fresh internal vs. deferred-retry work, and `max_hops` cycle breaking.
/// </summary>
public sealed class InternalDeliveryController : IAsyncDisposable
{
    private readonly string _orgName;
    private readonly KeyValuePair<string, object?> _orgTag;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, PriorityPermitGate> _targetGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PriorityPermitGate> _keyLocks = new(StringComparer.Ordinal);
    private readonly DeliveryPool _internalPool;
    private readonly DeliveryPool _retryPool;
    private readonly ConcurrentDictionary<string, int> _retryAttempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _scheduledRetries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Task> _activeRetryTasks = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _taskSeq;
    private int _inFlightRetries;
    private long _deferredCount;
    private long _retryCount;
    private long _maxHopsExceededCount;

    public DeliveryBindingEntry Binding { get; }
    /// <summary>Disable when the host drives deferred batches exclusively through explicit outbox recovery.</summary>
    public bool AutomaticDeferredRetries { get; set; } = true;
    public long DeferredCount => Interlocked.Read(ref _deferredCount);
    public long RetryCount => Interlocked.Read(ref _retryCount);
    public long MaxHopsExceededCount => Interlocked.Read(ref _maxHopsExceededCount);
    public int PendingDeferredCount => _scheduledRetries.Count;

    public InternalDeliveryController(string orgName, DeliveryBindingEntry? binding = null, TimeProvider? timeProvider = null)
    {
        _orgName = orgName;
        _orgTag = new("org.name", orgName);
        Binding = binding ?? DeliveryBindingEntry.Default;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _internalPool = new DeliveryPool(Math.Max(1, Binding.InternalConcurrency));
        _retryPool = new DeliveryPool(Math.Max(1, Binding.RetryConcurrency));
    }

    public PriorityPermitGate GetKeyLock(string lockKey)
        => _keyLocks.GetOrAdd(lockKey, static _ => new PriorityPermitGate(1));

    /// <summary>
    /// Acquires a per-target concurrency permit when `[delivery.targets.&lt;Target&gt;].max_concurrency > 0`.
    /// Returns null immediately (zero overhead) when the target has no concurrency cap.
    /// Throws <see cref="DeliveryDeferredException"/> when the permit is unavailable within `receiver_wait_ms`.
    /// </summary>
    public async ValueTask<IDisposable?> AcquireTargetPermitOrDeferAsync(
        string target, bool isInternal, bool isRetry, CancellationToken ct)
    {
        var cap = Binding.TargetMaxConcurrency(target);
        if (cap <= 0) return null;
        var gate = _targetGates.GetOrAdd(target, _ => new PriorityPermitGate(cap));
        if (!isInternal)
            return await gate.AcquireUnboundedAsync(isRetry: false, ct).ConfigureAwait(false);
        var permit = await gate.TryAcquireAsync(isRetry, Binding.ReceiverWaitMs, maxWaiters: 0, _timeProvider, ct).ConfigureAwait(false);
        if (permit is null)
            throw new DeliveryDeferredException($"target_concurrency:{target}");
        return permit;
    }

    /// <summary>
    /// Acquires the per-key actor lock. For internal hops, enforces `[delivery].max_waiters_per_key` and
    /// `[delivery].receiver_wait_ms`, throwing <see cref="DeliveryDeferredException"/> instead of blocking unboundedly.
    /// Deferred retries are prioritized ahead of fresh work (aging).
    /// </summary>
    public async ValueTask<IDisposable> AcquireKeyLockAsync(
        string lockKey, bool isInternal, bool isRetry, CancellationToken ct)
    {
        var gate = GetKeyLock(lockKey);
        if (!isInternal)
            return await gate.AcquireUnboundedAsync(isRetry: false, ct).ConfigureAwait(false);
        var permit = await gate.TryAcquireAsync(isRetry, Binding.ReceiverWaitMs, Binding.MaxWaitersPerKey, _timeProvider, ct).ConfigureAwait(false);
        if (permit is null)
            throw new DeliveryDeferredException($"key_contended:{lockKey}");
        return permit;
    }

    public bool IsHopLimitExceeded(int nextHopCount)
    {
        if (Binding.MaxHops <= 0 || nextHopCount <= Binding.MaxHops) return false;
        Interlocked.Increment(ref _maxHopsExceededCount);
        OrgTelemetry.DeliveryMaxHopsExceeded.Add(1, _orgTag);
        return true;
    }

    public void RecordDeferred(string reason)
    {
        Interlocked.Increment(ref _deferredCount);
        OrgTelemetry.DeliveryDeferred.Add(1, _orgTag, new KeyValuePair<string, object?>("reason", reason));
    }

    public void MarkAcknowledged(string batchKey)
    {
        _retryAttempts.TryRemove(batchKey, out _);
    }

    /// <summary>
    /// Schedules a deferred batch retry in the dedicated retry pool with jittered exponential backoff.
    /// Never blocks the caller and never acquires a slot from the ingress or fresh internal pools.
    /// </summary>
    public void ScheduleDeferredRetry(string batchKey, Func<CancellationToken, Task> deliverRetryAsync)
    {
        if (!AutomaticDeferredRetries || _disposeCts.IsCancellationRequested) return;
        if (!_scheduledRetries.TryAdd(batchKey, 0)) return;

        int attempt = _retryAttempts.AddOrUpdate(batchKey, 1, static (_, prev) => Math.Min(prev + 1, 16));
        var delay = RetryDelay(attempt);

        int id = Interlocked.Increment(ref _taskSeq);
        Interlocked.Increment(ref _inFlightRetries);
        Task task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(async () =>
            {
                var token = _disposeCts.Token;
                try
                {
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, _timeProvider, token).ConfigureAwait(false);
                    using var slot = await AcquireDeliverySlotAsync(isRetry: true, token).ConfigureAwait(false);
                    // Allow a subsequent deferral during this retry to re-schedule itself cleanly.
                    _scheduledRetries.TryRemove(batchKey, out _);
                    await deliverRetryAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    _scheduledRetries.TryRemove(batchKey, out _);
                }
                catch
                {
                    _scheduledRetries.TryRemove(batchKey, out _);
                }
                finally
                {
                    _activeRetryTasks.TryRemove(id, out _);
                    Interlocked.Decrement(ref _inFlightRetries);
                }
            });
        }
        _activeRetryTasks[id] = task;
        if (task.IsCompleted)
            _activeRetryTasks.TryRemove(id, out _);
    }

    /// <summary>The jittered exponential delay before retry number <paramref name="attempt"/> (from 1), within `[delivery].retry_backoff_ms`.</summary>
    public TimeSpan RetryDelay(int attempt)
    {
        double minMs = Math.Max(0, Binding.RetryBackoffMinMs ?? 25);
        double maxMs = Math.Max(minMs, Binding.RetryBackoffMaxMs ?? 2000);
        double expMs = Math.Min(maxMs, minMs * Math.Pow(2, Math.Clamp(attempt - 1, 0, 10)));
        return TimeSpan.FromMilliseconds(expMs * (0.5 + Random.Shared.NextDouble() * 0.5));
    }

    /// <summary>
    /// Waits for one of the `[delivery].internal_concurrency` slots for first deliveries, or, for a retry, one of the separate
    /// `[delivery].retry_concurrency` slots. Dispose it to give the slot back.
    /// </summary>
    public async Task<IDisposable> AcquireDeliverySlotAsync(bool isRetry, CancellationToken ct)
    {
        var pool = isRetry ? _retryPool : _internalPool;
        var slot = await pool.AcquireAsync(ct).ConfigureAwait(false);
        if (isRetry)
        {
            Interlocked.Increment(ref _retryCount);
            OrgTelemetry.DeliveryRetries.Add(1, _orgTag);
        }
        return slot;
    }

    /// <summary>Closing rejects new waiters but leaves the semaphore alive for every waiter or holder already admitted.</summary>
    private sealed class DeliveryPool(int permits)
    {
        private readonly object _lock = new();
        private readonly SemaphoreSlim _slots = new(permits, permits);
        private int _users;
        private bool _closed;

        public async Task<IDisposable> AcquireAsync(CancellationToken ct)
        {
            lock (_lock)
            {
                if (_closed) throw new ObjectDisposedException(nameof(InternalDeliveryController));
                _users++;
            }
            try
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
                return new DeliverySlot(this);
            }
            catch
            {
                Leave();
                throw;
            }
        }

        public void Close()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
                if (_users == 0) _slots.Dispose();
            }
        }

        private void Leave()
        {
            lock (_lock)
            {
                if (--_users == 0 && _closed) _slots.Dispose();
            }
        }

        private sealed class DeliverySlot(DeliveryPool pool) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (pool._lock)
                {
                    pool._slots.Release();
                    pool.Leave();
                }
            }
        }
    }

    /// <summary>
    /// Executes fresh internal batch work in the separate internal concurrency pool.
    /// </summary>
    public async Task RunInInternalPoolAsync(Func<Task> work, CancellationToken ct)
    {
        using var slot = await AcquireDeliverySlotAsync(isRetry: false, ct).ConfigureAwait(false);
        await work().ConfigureAwait(false);
    }

    /// <summary>Waits until all currently scheduled/running deferred retries settle.</summary>
    public async Task WaitForDeferredDeliveriesAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref _inFlightRetries) > 0 || !_activeRetryTasks.IsEmpty || !_scheduledRetries.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            if (timeout is { } limit && sw.Elapsed >= limit) return;
            var snapshot = _activeRetryTasks.Values.ToArray();
            if (snapshot.Length > 0)
            {
                var delay = timeout is { } t ? TimeSpan.FromMilliseconds(Math.Max(10, (t - sw.Elapsed).TotalMilliseconds)) : TimeSpan.FromSeconds(1);
                await Task.WhenAny(Task.WhenAll(snapshot), Task.Delay(delay, ct)).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _internalPool.Close();
        _retryPool.Close();
        _disposeCts.Cancel();
        var tasks = _activeRetryTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            // A tool that ignores its cancellation leaves its retry running. It still releases its slot, so the pools must stay.
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) when (tasks.Any(task => !task.IsCompleted)) { return; }
            catch { }
        }
        _disposeCts.Dispose();
    }
}
