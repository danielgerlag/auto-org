using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Server;

internal sealed record SkippedEvent(DateTimeOffset At, string Reason);

/// <summary>What is remembered about one `[events.&lt;name&gt;]` of one organization between checks.</summary>
internal sealed record EventState(string Incarnation, string Source)
{
    public const string Paused = "paused", OverLimit = "limit";
    public const int MaxSkipped = 50, MaxResultLength = 200_000, MaxHeard = 500, MaxCursorLength = 20_000;
    public const int MaxSeen = 20_000;
    private const int ForgetAfterDays = 30;

    /// <summary>New whenever it starts over, so the inbox doesn't take something from another source for a repeat.</summary>
    public string Epoch { get; init; } = "";
    /// <summary>The newest version of the organization that wrote this.</summary>
    public long Generation { get; init; }
    /// <summary>When it first read the source. What was there then is known, not new.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CheckedAt { get; init; }
    public DateTimeOffset? NextAt { get; init; }
    public DateTimeOffset? LastEventAt { get; init; }
    public long Delivered { get; init; }
    /// <summary>Every item already dealt with, and the day it was last listed. The inbox forgets repeats after a day, and an item can stay listed for months.</summary>
    public Dictionary<string, int> Seen { get; init; } = [];
    public string? LastResult { get; init; }
    public long Revision { get; init; }
    /// <summary>When messages were sent in the last hour.</summary>
    public List<DateTimeOffset> Recent { get; init; } = [];
    public List<SkippedEvent> Skipped { get; init; } = [];
    public int Failures { get; init; }
    public string? Problem { get; init; }
    public bool NeedsSignIn { get; init; }
    /// <summary>When a result shared nothing with the one before, so some items may have come and gone in between.</summary>
    public DateTimeOffset? MayHaveMissedAt { get; init; }
    public string? StoppedBy { get; init; }
    public DateTimeOffset? StoppedAt { get; init; }
    /// <summary>Where the service continues from. Without one it keeps no past events.</summary>
    public string? Cursor { get; init; }
    /// <summary>What happens while nobody is connected is lost, because the service keeps no past events.</summary>
    public bool Forgets { get; init; }
    /// <summary>The last events that were dealt with, because a service can tell about one again.</summary>
    public List<string> Heard { get; init; } = [];
    /// <summary>Who is told when a resource changes, so that several replicas don't all ask.</summary>
    public string? WatchedBy { get; init; }
    public DateTimeOffset? WatchedUntil { get; init; }
    /// <summary>The resource changed while it was being read, so what was read may be old already.</summary>
    public bool Woken { get; init; }
    public string? LeasedTo { get; init; }
    public DateTimeOffset? LeasedUntil { get; init; }

    /// <summary>A sign-in that is there again is reason enough to try, whatever was planned while it was missing.</summary>
    public bool IsDue(DateTimeOffset now, bool signedIn) => !(NextAt > now) || NeedsSignIn && signedIn;

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

    /// <summary>Changes when what is listened to changes, so what was seen before no longer says anything about what is new.</summary>
    public static string SourceOf(EventBindingEntry e) => e.Event is not null ? Hash(JsonSerializer.Serialize(new { e.Source, e.Event, e.Arguments }))
        : Hash(JsonSerializer.Serialize(new { e.Source, e.Tool, e.Resource, e.Arguments, e.Items, e.Id, e.ComparesWholeResult }));

    /// <summary>One thing found in a result. Without a payload it is only remembered: it was ignored, or didn't fit.</summary>
    internal sealed record Found(string Key, JsonObject? Payload, string? Skip = null);

    /// <summary>What is new in a result, and the state once all of it is dealt with except the messages still to send.</summary>
    public static (EventState Next, List<Found> New) Compare(EventBindingEntry entry, EventState state, SourceResult result, JsonObject schema, DateTimeOffset now)
    {
        var first = state.StartedAt is null;
        var next = state with { StartedAt = state.StartedAt ?? now, Failures = 0, Problem = null, NeedsSignIn = false };
        var tellFirst = !first || entry.Backfill;
        if (entry.ComparesWholeResult)
        {
            if (result.Text.Length > MaxResultLength) throw new InvalidOperationException($"the result is longer than {MaxResultLength:N0} characters.");
            if (!tellFirst) return (next with { LastResult = result.Text }, []);
            if (result.Text == state.LastResult) return (next, []);
            var (payload, problem) = EventMapper.Map(entry, schema, result.Data, result.Text, state.LastResult ?? "");
            // Numbered, because a result can change back to an earlier one.
            return (next, [new(Hash($"{state.Revision + 1}\n{result.Text}"), payload, problem)]);
        }

        var today = DateOnly.FromDateTime(now.UtcDateTime).DayNumber;
        var items = EventMapper.List(result.Data, entry.Items);
        var seen = new Dictionary<string, int>(state.Seen, StringComparer.Ordinal);
        var known = 0;
        var added = new List<Found>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var id = entry.Id is null ? null : EventMapper.Text(EventMapper.At(item, entry.Id));
            var key = Hash(id is null ? $"item\n{item?.ToJsonString()}" : $"id\n{id}");
            if (!taken.Add(key)) continue;
            if (seen.ContainsKey(key))
            {
                known++;
                seen[key] = today;
            }
            else if (!tellFirst || entry.Ignore.Any(i => EventMapper.Text(EventMapper.At(item, i.Key)) == i.Value)) seen[key] = today;
            else if (entry.Id is not null && id is null) added.Add(new(key, null, $"It has no '{entry.Id}', which says what makes an item new."));
            else
            {
                var (payload, problem) = EventMapper.Map(entry, schema, item);
                added.Add(new(key, payload, problem));
            }
        }
        if (taken.Count > MaxSeen) throw new InvalidOperationException($"there are more than {MaxSeen:N0} items in the list. Narrow it down with the tool's arguments.");
        // Only what is no longer listed is forgotten, however long ago the last check was.
        var gone = seen.Where(s => !taken.Contains(s.Key)).OrderBy(s => s.Value).ToList();
        var tooMany = seen.Count + added.Count - MaxSeen;
        foreach (var (i, (key, day)) in gone.Index())
            if (i < tooMany || today - day > ForgetAfterDays) seen.Remove(key);
        return (next with { Seen = seen, MayHaveMissedAt = !first && state.Seen.Count > 0 && taken.Count > 0 && known == 0 ? now : state.MayHaveMissedAt }, added);
    }

    private static string? KeyOf(JsonObject occurrence) => EventMapper.Text(occurrence["eventId"]) is { Length: > 0 } id ? Hash($"event\n{id}") : null;

    /// <summary>Whether an event was dealt with already, or is one the organization doesn't want.</summary>
    public bool IsToIgnore(EventBindingEntry entry, JsonObject occurrence)
        => KeyOf(occurrence) is { } key && Heard.Contains(key) || entry.Ignore.Any(i => EventMapper.Text(EventMapper.At(occurrence, i.Key)) == i.Value);

    /// <summary>What an event becomes.</summary>
    public Found Hear(EventBindingEntry entry, JsonObject occurrence, JsonObject schema)
    {
        if (KeyOf(occurrence) is not { } key) return new(Hash($"event without id\n{occurrence.ToJsonString()}"), null, "The service gave it no eventId.");
        var (payload, problem) = EventMapper.Map(entry, schema, occurrence);
        return new(key, payload, problem);
    }

    /// <summary>The state after one found thing is dealt with.</summary>
    public EventState After(Found found, EventBindingEntry entry, SourceResult result, DateTimeOffset now)
    {
        if (entry.Event is not null) return this with { Heard = Heard.Append(found.Key).TakeLast(MaxHeard).ToList() };
        if (entry.ComparesWholeResult) return this with { LastResult = result.Text, Revision = Revision + 1 };
        return this with { Seen = new(Seen, StringComparer.Ordinal) { [found.Key] = DateOnly.FromDateTime(now.UtcDateTime).DayNumber } };
    }

    public string MessageKey(Found found) => Hash($"{Epoch}\n{found.Key}");

    /// <summary>What a check decided, over what was kept meanwhile. Pausing doesn't wait for a check, but doesn't hide that the limit was reached either.</summary>
    public EventState Over(EventState kept)
    {
        var stopped = StoppedBy == OverLimit ? this : kept;
        return this with { LeasedTo = null, LeasedUntil = null, StoppedBy = stopped.StoppedBy, StoppedAt = stopped.StoppedAt, Generation = kept.Generation,
            WatchedBy = kept.WatchedBy, WatchedUntil = kept.WatchedUntil, Woken = false, NextAt = kept.Woken ? null : NextAt };
    }

    /// <summary>Listens again. Only the owner's approval of more messages starts the count again.</summary>
    public EventState Resumed() => this with { StoppedBy = null, StoppedAt = null, NextAt = null, Recent = StoppedBy == OverLimit ? [] : Recent };

    /// <summary>What another host kept, without anything that could keep it from listening here.</summary>
    public EventState ArrivedIn(OrgDeploymentRecord record, DateTimeOffset now) => this with
    {
        Incarnation = record.InboxScope, Generation = record.Generation, NextAt = null, LeasedTo = null, LeasedUntil = null, WatchedBy = null, WatchedUntil = null, Woken = false,
        Failures = 0, Problem = null, NeedsSignIn = false,
        Recent = Recent.Where(t => t <= now).ToList(), Seen = Seen.ToDictionary(s => s.Key, s => Math.Min(s.Value, DateOnly.FromDateTime(now.UtcDateTime).DayNumber), StringComparer.Ordinal)
    };

    /// <summary>Whether something that came from elsewhere can be what a host kept.</summary>
    public bool IsWhole => this is { Source: not null, Seen.Count: <= MaxSeen, Recent.Count: <= EventBindingEntry.MostPerHour, Skipped.Count: <= MaxSkipped, Heard.Count: <= MaxHeard, StoppedBy: null or Paused or OverLimit }
        && Skipped.All(s => s is { Reason: not null }) && (LastResult?.Length ?? 0) <= MaxResultLength && (Cursor?.Length ?? 0) <= MaxCursorLength;

    public EventState Skipping(string reason, DateTimeOffset now) => this with { Skipped = Skipped.Append(new(now, reason)).TakeLast(MaxSkipped).ToList() };

    public EventState Sent(DateTimeOffset now) => this with { Delivered = Delivered + 1, LastEventAt = now, Recent = Recent.Append(now).ToList() };
}
