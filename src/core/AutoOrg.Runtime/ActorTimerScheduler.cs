using System.Threading.Channels;

namespace AutoOrg.Runtime.Foundry;

public sealed record ScheduledTimerFire(
    string ActorName,
    string Key,
    string TimerName,
    string CorrelationId,
    string ScheduleId,
    long TickSeq);

/// <summary>
/// Scalable, drift-free, single-timer min-heap scheduler for `.aorg` ephemeral actor timers.
/// Manages thousands of logical actor timers using ONE `PriorityQueue` and ONE `TimeProvider` `ITimer`
/// (zero per-timer `Task.Delay` loops or `CancellationTokenSource` allocations), with deterministic
/// virtual-time support via `.NET` `TimeProvider`.
/// </summary>
public sealed class ActorTimerScheduler : IAsyncDisposable
{
    private sealed class TimerNode
    {
        public required string CompositeKey { get; init; }
        public required string ActorName { get; init; }
        public required string Key { get; init; }
        public required string TimerName { get; init; }
        public required string CorrelationId { get; init; }
        public required string ScheduleId { get; init; }
        public long DueUtcTicks { get; set; }
        public long? PeriodTicks { get; init; }
        public long TickSeq { get; set; }
        public bool Cancelled { get; set; }
    }

    private readonly Func<ScheduledTimerFire, CancellationToken, Task> _onFire;
    private readonly TimeProvider _timeProvider;
    private readonly object _lock = new();
    private readonly PriorityQueue<TimerNode, long> _heap = new();
    private readonly Dictionary<string, TimerNode> _active = new(StringComparer.Ordinal);
    private readonly ITimer _osTimer;
    private readonly Channel<ScheduledTimerFire> _dispatchChannel;
    private readonly SemaphoreSlim _dispatchConcurrency = new(32, 32);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _dispatchLoop;
    private bool _disposed;

    public TimeProvider TimeProvider => _timeProvider;

    public int ActiveCount
    {
        get { lock (_lock) return _active.Count; }
    }

    public ActorTimerScheduler(
        Func<ScheduledTimerFire, CancellationToken, Task> onFire,
        TimeProvider? timeProvider = null)
    {
        _onFire = onFire;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _dispatchChannel = Channel.CreateUnbounded<ScheduledTimerFire>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _osTimer = _timeProvider.CreateTimer(OnTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _dispatchLoop = Task.Run(DispatchLoopAsync);
    }

    private static string MakeKey(string actorName, string key, string timerName)
        => $"{actorName}\x1F{key}\x1F{timerName}";

    public void Schedule(
        string actorName,
        string key,
        string timerName,
        string correlationId,
        TimeSpan after,
        TimeSpan? every = null)
    {
        var ck = MakeKey(actorName, key, timerName);
        var delay = after < TimeSpan.Zero ? TimeSpan.Zero : after;
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var dueTicks = nowTicks + delay.Ticks;
        long? periodTicks = every is { } ev && ev > TimeSpan.Zero ? ev.Ticks : null;

        lock (_lock)
        {
            if (_disposed) return;
            if (_active.TryGetValue(ck, out var existing))
                existing.Cancelled = true;

            var node = new TimerNode
            {
                CompositeKey = ck,
                ActorName = actorName,
                Key = key,
                TimerName = timerName,
                CorrelationId = correlationId,
                ScheduleId = Guid.NewGuid().ToString("N")[..8],
                DueUtcTicks = dueTicks,
                PeriodTicks = periodTicks,
                TickSeq = 0,
                Cancelled = false
            };
            _active[ck] = node;
            _heap.Enqueue(node, dueTicks);
            ArmTimerLocked(nowTicks);
        }
    }

    public bool Cancel(string actorName, string key, string timerName)
    {
        var ck = MakeKey(actorName, key, timerName);
        lock (_lock)
        {
            if (!_active.Remove(ck, out var existing)) return false;
            existing.Cancelled = true;
            ArmTimerLocked(_timeProvider.GetUtcNow().UtcTicks);
            return true;
        }
    }

    private void OnTimerTick(object? _)
    {
        List<ScheduledTimerFire>? toFire = null;
        lock (_lock)
        {
            if (_disposed) return;
            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;

            while (_heap.TryPeek(out var head, out var dueTicks))
            {
                if (head.Cancelled)
                {
                    _heap.Dequeue();
                    continue;
                }
                if (dueTicks > nowTicks)
                    break;

                _heap.Dequeue();
                head.TickSeq++;
                toFire ??= [];
                toFire.Add(new ScheduledTimerFire(
                    head.ActorName,
                    head.Key,
                    head.TimerName,
                    head.CorrelationId,
                    head.ScheduleId,
                    head.TickSeq));

                if (head.PeriodTicks is { } periodTicks)
                {
                    // Drift-free schedule advance; if severely overdue, snap forward cleanly without burst-flooding
                    long nextDue = dueTicks + periodTicks;
                    if (nextDue <= nowTicks)
                        nextDue = nowTicks + periodTicks;
                    head.DueUtcTicks = nextDue;
                    _heap.Enqueue(head, nextDue);
                }
                else
                {
                    if (_active.TryGetValue(head.CompositeKey, out var cur) && ReferenceEquals(cur, head))
                        _active.Remove(head.CompositeKey);
                }
            }

            ArmTimerLocked(nowTicks);
        }

        if (toFire is not null)
        {
            foreach (var fire in toFire)
                _dispatchChannel.Writer.TryWrite(fire);
        }
    }

    private void ArmTimerLocked(long nowTicks)
    {
        while (_heap.TryPeek(out var head, out _))
        {
            if (!head.Cancelled) break;
            _heap.Dequeue();
        }

        if (!_heap.TryPeek(out _, out var earliestTicks))
        {
            _osTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        long deltaTicks = earliestTicks - nowTicks;
        var dueIn = deltaTicks <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(deltaTicks);
        // ITimer max dueTime is ~49 days (uint.MaxValue - 1 ms); clamp safely and re-arm on wakeup
        var maxWait = TimeSpan.FromDays(24);
        if (dueIn > maxWait) dueIn = maxWait;
        _osTimer.Change(dueIn, Timeout.InfiniteTimeSpan);
    }

    private async Task DispatchLoopAsync()
    {
        var token = _cts.Token;
        try
        {
            await foreach (var fire in _dispatchChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await _dispatchConcurrency.WaitAsync(token).ConfigureAwait(false);
                // Bounded concurrent dispatch so one slow turn never stalls other timers and bursts never starve ThreadPool
                _ = Task.Run(async () =>
                {
                    try { await _onFire(fire, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch { /* timer errors must not crash background scheduler */ }
                    finally { try { _dispatchConcurrency.Release(); } catch (ObjectDisposedException) { } }
                }, token);
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var node in _active.Values) node.Cancelled = true;
            _active.Clear();
            _heap.Clear();
        }
        try { await _osTimer.DisposeAsync().ConfigureAwait(false); } catch { }
        _dispatchChannel.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        try { await _dispatchLoop.ConfigureAwait(false); } catch { }
        _dispatchConcurrency.Dispose();
        _cts.Dispose();
    }
}
