using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record DueReminderTick(
    string ActorName,
    string Key,
    string ReminderName,
    string CorrelationId,
    long TickSeq,
    string ScheduleId = "",
    DateTimeOffset ClaimedAt = default,
    TimeSpan? Period = null);

public sealed record ScheduledReminderInfo(
    string ActorName,
    string Key,
    string ReminderName,
    string CorrelationId,
    DateTimeOffset NextDueAt,
    TimeSpan? Period,
    long TickSeq);

/// <summary>
/// Backend-agnostic durable reminder store powering `.aorg` `reminder` / `cancel reminder` / `on reminder`.
/// Survives process crashes and scales horizontally across pods without coupling `OrgFabricEngine` to any specific DB:
///   - `PeekNextDueAsync`: lets `ReminderScheduler` sleep until the exact earliest deadline (0 idle QPS!)
///   - `StartWakeupListenerAsync`: lets push-capable backends (InMemory, JsonDir, Postgres LISTEN/NOTIFY, Cosmos Change Feed)
///     wake the scheduler immediately when an earlier reminder is scheduled on any pod.
/// </summary>
public interface IReminderStore
{
    /// <summary>
    /// Optional fallback reconcile interval in case a cross-pod wakeup notification is missed (or for stores
    /// without push wakeup like Azure Table). Return `Timeout.InfiniteTimeSpan` when local push is authoritative.
    /// </summary>
    TimeSpan SafetyReconcileInterval => TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a claimed reminder stays invisible to other claimers before it is redelivered if
    /// <see cref="CompleteAsync"/> has not been called.
    /// </summary>
    TimeSpan LeaseDuration { get => TimeSpan.FromSeconds(60); set { } }

    Task ScheduleAsync(
        string actorName,
        string key,
        string reminderName,
        string correlationId,
        TimeSpan after,
        TimeSpan? every = null,
        CancellationToken ct = default);

    Task CancelAsync(
        string actorName,
        string key,
        string reminderName,
        CancellationToken ct = default);

    Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default);

    Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default);

    Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
        => Task.CompletedTask;

    Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default);

    Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
        => Task.CompletedTask;
}

public static class ReminderStoreFactory
{
    private static readonly ConcurrentDictionary<string, Func<ActorStoreBindingEntry, string?, IReminderStore>> _registry =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string backendName, Func<ActorStoreBindingEntry, string?, IReminderStore> factory)
        => _registry[backendName] = factory;

    public static IReminderStore Create(ActorStoreBindingEntry? binding, string? baseDirectory, TimeProvider? timeProvider = null)
        => Create(binding, baseDirectory, timeProvider, null);

    public static IReminderStore Create(ActorStoreBindingEntry? binding, string? baseDirectory, TimeProvider? timeProvider, RuntimeProviders? plugins)
    {
        if (binding is null || string.Equals(binding.Backend, "in_memory", StringComparison.OrdinalIgnoreCase))
            return new InMemoryReminderStore(timeProvider);

        if (plugins?.Reminder.GetValueOrDefault(binding.Backend) is { } scoped)
            return scoped(binding, baseDirectory, timeProvider);
        if (_registry.TryGetValue(binding.Backend, out var customFactory))
            return customFactory(binding, baseDirectory);

        if (string.Equals(binding.Backend, "json_dir", StringComparison.OrdinalIgnoreCase))
        {
            var rel = string.IsNullOrWhiteSpace(binding.Path) ? "data/actors" : binding.Path;
            var root = baseDirectory ?? Directory.GetCurrentDirectory();
            var actorDir = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
            var remDir = Path.Combine(actorDir, "_reminders");
            return new JsonDirReminderStore(remDir, timeProvider);
        }

        // Fallback gracefully to in-memory if a custom actor backend didn't register a reminder plugin
        return new InMemoryReminderStore(timeProvider);
    }
}

public sealed class InMemoryReminderStore(TimeProvider? timeProvider = null, Func<string>? scheduleId = null) : IReminderStore
{
    private sealed class Entry
    {
        public required string ActorName { get; init; }
        public required string Key { get; init; }
        public required string ReminderName { get; init; }
        public required string CorrelationId { get; set; }
        public required string ScheduleId { get; set; }
        public DateTimeOffset NextDueAt { get; set; }
        public TimeSpan? Period { get; set; }
        public long TickSeq { get; set; }
    }

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<Action<DateTimeOffset?>> _wakeupListeners = [];

    public TimeSpan SafetyReconcileInterval => Timeout.InfiniteTimeSpan;
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    private static string CompositeKey(string actorName, string key, string reminderName)
        => $"{actorName}\x1F{key}\x1F{reminderName}";

    public Task ScheduleAsync(
        string actorName,
        string key,
        string reminderName,
        string correlationId,
        TimeSpan after,
        TimeSpan? every = null,
        CancellationToken ct = default)
    {
        var ck = CompositeKey(actorName, key, reminderName);
        var dueAt = _time.GetUtcNow() + (after < TimeSpan.Zero ? TimeSpan.Zero : after);
        var schedId = scheduleId?.Invoke() ?? Guid.NewGuid().ToString("N")[..8];
        List<Action<DateTimeOffset?>> listeners;
        lock (_lock)
        {
            _entries[ck] = new Entry
            {
                ActorName = actorName,
                Key = key,
                ReminderName = reminderName,
                CorrelationId = correlationId,
                ScheduleId = schedId,
                NextDueAt = dueAt,
                Period = every,
                TickSeq = 0
            };
            listeners = _wakeupListeners.ToList();
        }
        foreach (var cb in listeners)
        {
            try { cb(dueAt); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
    {
        lock (_lock) _entries.Remove(CompositeKey(actorName, key, reminderName));
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            DateTimeOffset? earliest = null;
            foreach (var e in _entries.Values)
            {
                if (actorPrefix is not null && !e.ActorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
                if (earliest is null || e.NextDueAt < earliest.Value)
                    earliest = e.NextDueAt;
            }
            return Task.FromResult(earliest);
        }
    }

    public Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var due = new List<DueReminderTick>();
        lock (_lock)
        {
            foreach (var e in _entries.Values)
            {
                if (actorPrefix is not null && !e.ActorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
                if (e.NextDueAt > now) continue;
                var period = e.Period is { } p && p > TimeSpan.Zero ? p : (TimeSpan?)null;
                due.Add(new DueReminderTick(e.ActorName, e.Key, e.ReminderName, e.CorrelationId, e.TickSeq + 1, e.ScheduleId, now, period));
                e.NextDueAt = now + LeaseDuration;
            }
        }
        return Task.FromResult<IReadOnlyList<DueReminderTick>>(due);
    }

    public Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
    {
        var ck = CompositeKey(tick.ActorName, tick.Key, tick.ReminderName);
        lock (_lock)
        {
            if (!_entries.TryGetValue(ck, out var e)) return Task.CompletedTask;
            if (!string.Equals(e.ScheduleId, tick.ScheduleId, StringComparison.Ordinal) || e.TickSeq != tick.TickSeq - 1)
                return Task.CompletedTask;
            if (e.Period is { } period && period > TimeSpan.Zero)
            {
                e.TickSeq = tick.TickSeq;
                var baseTime = tick.ClaimedAt == default ? _time.GetUtcNow() : tick.ClaimedAt;
                e.NextDueAt = baseTime + period;
            }
            else
            {
                _entries.Remove(ck);
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<ScheduledReminderInfo>>(
                _entries.Values
                    .Where(e => actorPrefix is null || e.ActorName.StartsWith(actorPrefix, StringComparison.Ordinal))
                    .Select(e => new ScheduledReminderInfo(
                        e.ActorName, e.Key, e.ReminderName, e.CorrelationId, e.NextDueAt, e.Period, e.TickSeq)).ToList());
        }
    }

    public Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
    {
        lock (_lock) _wakeupListeners.Add(onEarlierDue);
        if (ct.CanBeCanceled)
            ct.Register(() => { lock (_lock) _wakeupListeners.Remove(onEarlierDue); });
        return Task.CompletedTask;
    }
}

/// <summary>
/// File-backed durable reminder store (`[actors] backend = "json_dir"`) with atomic temp-file writes
/// and instant in-process wakeup notifications (zero busy-polling).
/// </summary>
public sealed class JsonDirReminderStore : IReminderStore
{
    private sealed record ReminderFileDto(
        string ActorName,
        string Key,
        string ReminderName,
        string CorrelationId,
        string ScheduleId,
        DateTimeOffset NextDueAt,
        long? PeriodMs,
        long TickSeq);

    private readonly string _rootDir;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly List<Action<DateTimeOffset?>> _wakeupListeners = [];

    public TimeSpan SafetyReconcileInterval => Timeout.InfiniteTimeSpan;
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    public JsonDirReminderStore(string rootDir, TimeProvider? timeProvider = null)
    {
        _rootDir = Path.GetFullPath(rootDir);
        _time = timeProvider ?? TimeProvider.System;
        Directory.CreateDirectory(_rootDir);
    }

    private static string Sanitize(string s)
        => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private string PathFor(string actorName, string key, string reminderName)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{actorName}\x1F{key}\x1F{reminderName}")))[..12].ToLowerInvariant();
        var prefix = $"{Sanitize(actorName)}__{Sanitize(key)}__{Sanitize(reminderName)}";
        if (prefix.Length > 80) prefix = prefix[..80];
        return Path.Combine(_rootDir, $"{prefix}__{hash}.reminder.json");
    }

    public Task ScheduleAsync(
        string actorName,
        string key,
        string reminderName,
        string correlationId,
        TimeSpan after,
        TimeSpan? every = null,
        CancellationToken ct = default)
    {
        var dueAt = _time.GetUtcNow() + (after < TimeSpan.Zero ? TimeSpan.Zero : after);
        var dto = new ReminderFileDto(
            actorName, key, reminderName, correlationId,
            Guid.NewGuid().ToString("N")[..8],
            dueAt,
            every is { } ev && ev > TimeSpan.Zero ? (long)ev.TotalMilliseconds : null,
            0);
        List<Action<DateTimeOffset?>> listeners;
        lock (_lock)
        {
            Directory.CreateDirectory(_rootDir);
            var target = PathFor(actorName, key, reminderName);
            AtomicFileIO.WriteAllText(target, JsonSerializer.Serialize(dto), flush: false);
            listeners = _wakeupListeners.ToList();
        }
        foreach (var cb in listeners)
        {
            try { cb(dueAt); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var target = PathFor(actorName, key, reminderName);
            if (File.Exists(target)) AtomicFileIO.Delete(target);
        }
        return Task.CompletedTask;
    }

    // All scans hold _lock. Avoid repeating the same warning on every scheduler wakeup.
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private ReminderFileDto? ReadReminderFile(string path)
    {
        var json = AtomicFileIO.ReadAllText(path);
        try
        {
            var dto = ParseReminderFile(json) ?? throw new JsonException("Missing required reminder fields.");
            _warned.Remove(path);
            return dto;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            if (_warned.Count >= 1024) _warned.Clear();
            if (_warned.Add(path)) Console.Error.WriteLine($"warning: Skipping invalid reminder '{path}': {ex.Message}");
            return null;
        }
    }

    private static ReminderFileDto? ParseReminderFile(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        static string? Str(JsonElement el, string a, string b)
            => el.TryGetProperty(a, out var v) ? v.GetString() : (el.TryGetProperty(b, out var v2) ? v2.GetString() : null);
        var actor = Str(root, "ActorName", "actor_name");
        var key = Str(root, "Key", "key");
        var name = Str(root, "ReminderName", "reminder_name");
        var corr = Str(root, "CorrelationId", "correlation_id");
        if (actor is null || key is null || name is null || corr is null) return null;
        var schedId = Str(root, "ScheduleId", "schedule_id") ?? "";

        DateTimeOffset nextDue;
        if (root.TryGetProperty("NextDueAt", out var nd) || root.TryGetProperty("next_due_at", out nd))
        {
            nextDue = nd.ValueKind == JsonValueKind.Number
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(nd.GetDouble() * 1000.0))
                : nd.GetDateTimeOffset();
        }
        else return null;

        long? periodMs = null;
        if ((root.TryGetProperty("PeriodMs", out var pm) || root.TryGetProperty("period_ms", out pm)) && pm.ValueKind == JsonValueKind.Number)
            periodMs = pm.GetInt64();
        else if (root.TryGetProperty("period_sec", out var ps) && ps.ValueKind == JsonValueKind.Number)
            periodMs = (long)Math.Round(ps.GetDouble() * 1000.0);

        long tickSeq = 0;
        if ((root.TryGetProperty("TickSeq", out var ts) || root.TryGetProperty("tick_seq", out ts)) && ts.ValueKind == JsonValueKind.Number)
            tickSeq = ts.GetInt64();

        return new ReminderFileDto(actor, key, name, corr, schedId, nextDue, periodMs, tickSeq);
    }

    public Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            DateTimeOffset? earliest = null;
            if (!Directory.Exists(_rootDir)) return Task.FromResult<DateTimeOffset?>(null);
            foreach (var file in Directory.EnumerateFiles(_rootDir, "*.reminder.json"))
            {
                var dto = ReadReminderFile(file);
                if (dto is null) continue;
                if (actorPrefix is not null && !dto.ActorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
                if (earliest is null || dto.NextDueAt < earliest.Value)
                    earliest = dto.NextDueAt;
            }
            return Task.FromResult(earliest);
        }
    }

    public Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var due = new List<DueReminderTick>();
        lock (_lock)
        {
            if (!Directory.Exists(_rootDir)) return Task.FromResult<IReadOnlyList<DueReminderTick>>(due);
            foreach (var file in Directory.GetFiles(_rootDir, "*.reminder.json"))
            {
                var dto = ReadReminderFile(file);
                if (dto is null) continue;
                if (actorPrefix is not null && !dto.ActorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
                if (dto.NextDueAt > now) continue;

                var period = dto.PeriodMs is { } pms and > 0 ? TimeSpan.FromMilliseconds(pms) : (TimeSpan?)null;
                due.Add(new DueReminderTick(dto.ActorName, dto.Key, dto.ReminderName, dto.CorrelationId, dto.TickSeq + 1, dto.ScheduleId, now, period));
                var leased = dto with { NextDueAt = now + LeaseDuration };
                AtomicFileIO.WriteAllText(file, JsonSerializer.Serialize(leased), flush: false);
            }
        }
        return Task.FromResult<IReadOnlyList<DueReminderTick>>(due);
    }

    private (string File, ReminderFileDto Dto)? FindMatchingFileLocked(DueReminderTick tick)
    {
        static bool Matches(ReminderFileDto? dto, DueReminderTick t) =>
            dto is not null
            && string.Equals(dto.ActorName, t.ActorName, StringComparison.Ordinal)
            && string.Equals(dto.Key, t.Key, StringComparison.Ordinal)
            && string.Equals(dto.ReminderName, t.ReminderName, StringComparison.Ordinal)
            && string.Equals(dto.ScheduleId, t.ScheduleId, StringComparison.Ordinal)
            && dto.TickSeq == t.TickSeq - 1;

        var canonical = PathFor(tick.ActorName, tick.Key, tick.ReminderName);
        if (File.Exists(canonical))
        {
            var dto = ReadReminderFile(canonical);
            if (Matches(dto, tick)) return (canonical, dto!);
        }

        if (!Directory.Exists(_rootDir)) return null;
        foreach (var file in Directory.EnumerateFiles(_rootDir, "*.reminder.json"))
        {
            if (string.Equals(file, canonical, StringComparison.OrdinalIgnoreCase)) continue;
            var dto = ReadReminderFile(file);
            if (Matches(dto, tick)) return (file, dto!);
        }
        return null;
    }

    public Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (FindMatchingFileLocked(tick) is not var (file, dto))
                return Task.CompletedTask;
            if (dto.PeriodMs is { } pms and > 0)
            {
                var baseTime = tick.ClaimedAt == default ? _time.GetUtcNow() : tick.ClaimedAt;
                var updated = dto with { TickSeq = tick.TickSeq, NextDueAt = baseTime + TimeSpan.FromMilliseconds(pms) };
                AtomicFileIO.WriteAllText(file, JsonSerializer.Serialize(updated), flush: false);
            }
            else
            {
                AtomicFileIO.Delete(file);
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var list = new List<ScheduledReminderInfo>();
        lock (_lock)
        {
            if (!Directory.Exists(_rootDir)) return Task.FromResult<IReadOnlyList<ScheduledReminderInfo>>(list);
            foreach (var file in Directory.EnumerateFiles(_rootDir, "*.reminder.json"))
            {
                var dto = ReadReminderFile(file);
                if (dto is null) continue;
                if (actorPrefix is not null && !dto.ActorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
                list.Add(new ScheduledReminderInfo(
                    dto.ActorName, dto.Key, dto.ReminderName, dto.CorrelationId,
                    dto.NextDueAt, dto.PeriodMs is { } pms ? TimeSpan.FromMilliseconds(pms) : null, dto.TickSeq));
            }
        }
        return Task.FromResult<IReadOnlyList<ScheduledReminderInfo>>(list.OrderBy(x => x.NextDueAt).ToList());
    }

    public Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
    {
        lock (_lock) _wakeupListeners.Add(onEarlierDue);
        if (ct.CanBeCanceled)
            ct.Register(() => { lock (_lock) _wakeupListeners.Remove(onEarlierDue); });
        return Task.CompletedTask;
    }
}

/// <summary>
/// Event-driven, exact-deadline durable reminder dispatcher (ZERO fixed-interval busy polling!).
/// Sleeps on a single `TimeProvider` `ITimer` until `PeekNextDueAsync()` — or indefinitely if no
/// reminders exist — waking immediately on `StartWakeupListenerAsync` (e.g., Postgres `LISTEN/NOTIFY`
/// or local `ScheduleAsync`) plus an optional low-frequency safety reconcile for distributed stores.
/// </summary>
public sealed class ReminderScheduler : IAsyncDisposable
{
    private readonly IReminderStore _store;
    private readonly Func<DueReminderTick, CancellationToken, Task> _onDue;
    private readonly bool _acknowledge;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly ITimer _wakeTimer;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;
    private readonly TimeSpan _drainTimeout;
    private long _cycleCount;
    private long _armedDeadline = long.MaxValue;
    private int _disposed;

    public long CycleCount => Interlocked.Read(ref _cycleCount);
    internal bool IsArmedFor(DateTimeOffset deadline)
        => Interlocked.Read(ref _armedDeadline) == deadline.UtcTicks && _signal.CurrentCount == 0;

    public ReminderScheduler(
        IReminderStore store,
        Func<DueReminderTick, CancellationToken, Task> onDue,
        TimeProvider? timeProvider = null,
        TimeSpan? drainTimeout = null,
        bool acknowledge = true)
    {
        _store = store;
        _onDue = onDue;
        _time = timeProvider ?? TimeProvider.System;
        _acknowledge = acknowledge;
        _drainTimeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        if (_drainTimeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(drainTimeout));
        _wakeTimer = _time.CreateTimer(_ => SignalWakeup(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _loopTask = Task.Run(RunLoopAsync);
    }

    public void SignalWakeup()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (_signal.CurrentCount == 0)
                _signal.Release();
        }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// Dispatches a leased reminder tick and completes it in <paramref name="store"/> only on success.
    /// If dispatch fails, the lease expires and the store redelivers the same <c>TickSeq</c>.
    /// </summary>
    public static async Task<bool> DispatchTickAsync(
        IReminderStore store,
        Func<DueReminderTick, CancellationToken, Task> onDue,
        DueReminderTick tick,
        CancellationToken ct = default)
    {
        try
        {
            await onDue(tick, ct).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            await store.CompleteAsync(tick, ct).ConfigureAwait(false);
        }
        catch
        {
            /* dispatched; if completion fails transiently, the lease will expire and the actor deduplicates the redelivered tick_seq */
        }
        return true;
    }

    private async Task RunLoopAsync()
    {
        var token = _cts.Token;
        try
        {
            await _store.StartWakeupListenerAsync(due =>
            {
                // A later local insertion cannot advance the current alarm. Avoid
                // two full directory scans for every new long-lived reminder.
                if (_store is JsonDirReminderStore && due is { } at && at.UtcTicks >= Interlocked.Read(ref _armedDeadline)) return;
                SignalWakeup();
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch { /* safety reconcile still runs if listener fails transiently */ }

        while (Volatile.Read(ref _disposed) == 0 && !token.IsCancellationRequested)
        {
            try
            {
                // During a scan always accept notifications, including writes racing PeekNextDueAsync.
                Interlocked.Exchange(ref _armedDeadline, long.MaxValue);
                Interlocked.Increment(ref _cycleCount);
                var due = await _store.ClaimDueAsync(ct: token).ConfigureAwait(false);
                // Drain claimed ticks while active; if cancellation arrives, leave the rest unacknowledged for store lease expiry and redelivery.
                foreach (var tick in due)
                {
                    if (token.IsCancellationRequested) break;
                    if (_acknowledge) await DispatchTickAsync(_store, _onDue, tick, token).ConfigureAwait(false);
                    else
                    {
                        try { await _onDue(tick, token).ConfigureAwait(false); }
                        catch { /* the store's lease expires if dispatch or acknowledgement fails */ }
                    }
                }
                if (Volatile.Read(ref _disposed) != 0 || token.IsCancellationRequested) break;

                var nextDue = await _store.PeekNextDueAsync(ct: token).ConfigureAwait(false);
                var safety = _store.SafetyReconcileInterval;
                TimeSpan sleep = Timeout.InfiniteTimeSpan;

                if (nextDue is { } nd)
                {
                    var delta = nd - _time.GetUtcNow();
                    if (delta <= TimeSpan.Zero)
                    {
                        if (due.Count > 0) continue; // full batch claimed; drain remaining due rows immediately
                        // Clock-skew guard: ClaimDueAsync returned 0 rows (DB clock behind pod clock) — avoid tight spin!
                        sleep = TimeSpan.FromMilliseconds(25);
                    }
                    else
                    {
                        sleep = delta;
                    }
                }
                if (safety != Timeout.InfiniteTimeSpan && safety > TimeSpan.Zero)
                {
                    if (sleep == Timeout.InfiniteTimeSpan || safety < sleep)
                        sleep = safety;
                }
                if (sleep != Timeout.InfiniteTimeSpan && sleep > TimeSpan.FromDays(24))
                    sleep = TimeSpan.FromDays(24);

                if (Volatile.Read(ref _disposed) != 0) break;
                _wakeTimer.Change(sleep, Timeout.InfiniteTimeSpan);
                Interlocked.Exchange(ref _armedDeadline, nextDue?.UtcTicks ?? long.MaxValue);
                await _signal.WaitAsync(token).ConfigureAwait(false);
                _wakeTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                if (Volatile.Read(ref _disposed) != 0) break;
                // Transient DB error: back off briefly then retry
                try
                {
                    _wakeTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
                    await _signal.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _wakeTimer.DisposeAsync().ConfigureAwait(false); } catch { }
        // Wake the sleep wait without aborting already-claimed ticks in flight
        try { if (_signal.CurrentCount == 0) _signal.Release(); } catch { }
        try
        {
            if (_drainTimeout > TimeSpan.Zero)
                await Task.WhenAny(_loopTask, Task.Delay(_drainTimeout)).ConfigureAwait(false);
            try { _cts.Cancel(); } catch { }
            // An adapter can ignore cancellation indefinitely. The loop keeps its token and exits when it returns.
            if (_loopTask.IsCompleted) await _loopTask.ConfigureAwait(false);
        }
        catch { }
        _signal.Dispose();
        _cts.Dispose();
    }
}
