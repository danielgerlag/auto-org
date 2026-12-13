using System.Collections.Concurrent;

namespace AutoOrg.Runtime.Foundry;

public sealed record DueReminderTick(
    string ActorName,
    string Key,
    string ReminderName,
    string CorrelationId,
    long TickSeq,
    string ScheduleId = "");

public sealed record ScheduledReminderInfo(
    string ActorName,
    string Key,
    string ReminderName,
    string CorrelationId,
    DateTimeOffset NextDueAt,
    TimeSpan? Period,
    long TickSeq);

/// <summary>
/// Durable reminder persistence store powering `.aorg` `schedule_reminder` / `cancel_reminder` / `on reminder`.
/// Survives process crashes and scales horizontally across pods (Postgres uses `FOR UPDATE SKIP LOCKED`).
/// </summary>
public interface IReminderStore
{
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

    Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default);

    Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default);
}

public sealed class InMemoryReminderStore : IReminderStore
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

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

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
        var dueAt = DateTimeOffset.UtcNow + (after < TimeSpan.Zero ? TimeSpan.Zero : after);
        var schedId = Guid.NewGuid().ToString("N")[..8];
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
        }
        return Task.CompletedTask;
    }

    public Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
    {
        lock (_lock) _entries.Remove(CompositeKey(actorName, key, reminderName));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var due = new List<DueReminderTick>();
        lock (_lock)
        {
            var toRemove = new List<string>();
            foreach (var (ck, e) in _entries)
            {
                if (actorPrefix is not null && !e.ActorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
                if (e.NextDueAt > now) continue;
                e.TickSeq++;
                due.Add(new DueReminderTick(e.ActorName, e.Key, e.ReminderName, e.CorrelationId, e.TickSeq, e.ScheduleId));
                if (e.Period is { } period && period > TimeSpan.Zero)
                    e.NextDueAt = now + period;
                else
                    toRemove.Add(ck);
            }
            foreach (var ck in toRemove) _entries.Remove(ck);
        }
        return Task.FromResult<IReadOnlyList<DueReminderTick>>(due);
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
}
