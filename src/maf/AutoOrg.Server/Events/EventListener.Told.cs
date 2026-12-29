using System.Text.Json.Nodes;
using System.Threading.Channels;
using AutoOrg.Core;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>
/// Listening to what a server tells by itself. An MCP event has one connection that stays open, or is polled as often as the
/// server says. A place is saved only after its event is stored. A resource that changes only brings its next check forward.
/// </summary>
internal sealed partial class EventListener
{
    private const int StreamsPerOwner = 40, PollBatch = 50, PagesInARow = 100;
    private const string Watching = " updates";
    private static readonly TimeSpan OpeningLimit = TimeSpan.FromSeconds(60), LongestPoll = TimeSpan.FromDays(1), LongestOutage = TimeSpan.FromMinutes(5), LongestHeartbeat = TimeSpan.FromMinutes(10);
    /// <summary>A connection that lasted this long worked, so the next problem is a new one.</summary>
    private static readonly TimeSpan Steady = TimeSpan.FromMinutes(1);

    private sealed record Run(OrgDeploymentRecord Record, CancellationTokenSource Stop);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _streams = new(StringComparer.Ordinal);

    private TimeSpan Tick => _lease / 3;
    private TimeSpan Soon => _interval ?? TimeSpan.FromSeconds(5);
    private TimeSpan LooksAgain => _interval is null ? TimeSpan.FromMinutes(10) : Tick;

    /// <summary>Ends what listens to an organization that was changed, stopped or deleted.</summary>
    private void EndStale(IReadOnlyList<OrgDeploymentRecord> records)
    {
        foreach (var (key, run) in _runs)
            if (records.FirstOrDefault(r => r.OrgId == run.Record.OrgId) is not { } now || !Listens(now) || now.Generation != run.Record.Generation || now.Incarnation != run.Record.Incarnation) End(key);
    }

    private void End(string key)
    {
        if (!_runs.TryGetValue(key, out var run)) return;
        try { run.Stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // ---------------------------------------------------------------- MCP events

    /// <summary>One subscription while it is held. What it decides is written down at once, and nothing after somebody else took over or paused it.</summary>
    private sealed class Held(EventListener owner, IHostStore store, string document, EventState state, SecretRedactor redactor, CancellationTokenSource stop)
    {
        private DateTimeOffset _savedAt = DateTimeOffset.UtcNow;

        public EventState State { get; private set; } = state;
        public CancellationToken Stopped => stop.Token;
        public bool HasSecret(string text) => redactor.Redact(text) != text;

        private bool Has(EventState? kept) => kept?.LeasedTo == owner._me && kept.Incarnation == State.Incarnation && kept.Source == State.Source;

        public void Save(EventState next)
        {
            _savedAt = DateTimeOffset.UtcNow;
            var saved = store.Update<EventState>(document, kept => Has(kept) ? next.Over(kept!) with { LeasedTo = owner._me, LeasedUntil = _savedAt + owner._lease } : null);
            State = saved ?? next;
            if (saved is null || saved.StoppedBy is not null) stop.Cancel();
        }

        /// <summary>For what a service can say as often as it likes. It is written down at most once a second.</summary>
        public void Note(EventState next)
        {
            var since = DateTimeOffset.UtcNow - _savedAt;
            if (since >= owner.Tick || since >= TimeSpan.FromSeconds(1) && next.Cursor != State.Cursor) Save(next);
            else State = next;
        }

        /// <summary>Lets go. Without a result nothing else changes: somebody may have started it again meanwhile.</summary>
        public void Release(EventState? result) => store.Update<EventState>(document, kept => !Has(kept) ? null
            : result?.Over(kept!) ?? kept! with { LeasedTo = null, LeasedUntil = null });
    }

    /// <summary>Listens to an event until something ends it. Returns when to try again.</summary>
    private async Task<DateTimeOffset> ReceiveAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, CancellationToken stopping)
    {
        var (store, document, connections) = (StoreOf(record.OrgId), DocumentOf(record.OrgId, name), _profile.OwnerOf(record.OrgId).Connections);
        var state = Current(store.TryRead<EventState>(document), record, entry);
        var connection = connections.Tools.ForSource(entry.Source);
        var signedIn = connection is { Status: ToolConnection.Connected };
        if (state.StoppedBy is not null) return DateTimeOffset.MaxValue;
        if (!state.IsDue(DateTimeOffset.UtcNow, signedIn)) return state.NextAt!.Value;
        if (!await IsCurrentAsync(record, stopping)) return DateTimeOffset.UtcNow;
        var (leased, notYet) = Lease(store, document, record, entry, signedIn);
        if (leased is null) return notYet ?? DateTimeOffset.UtcNow + Busy;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _runs[document] = new(record, stop);
        var held = new Held(this, store, document, leased, connections.RedactorFor(record), stop);
        var place = StreamsOf(record);
        var began = DateTimeOffset.UtcNow;
        EventState? end = null;
        try
        {
            if (!signedIn) end = NotSignedIn(held.State, connection);
            else if (!place.Wait(0)) end = Failed(held.State, $"More than {StreamsPerOwner} events are listened to at once.", LongestOutage, LongestOutage);
            else
                try
                {
                    await ListenAsync(record, name, entry, held).ConfigureAwait(false);
                    // The service may end a connection whenever it likes. One that keeps doing so is asked less and less often.
                    end = Failed(Lately(), null, Soon, LongestOutage);
                }
                finally { place.Release(); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            end = ReconnectException.In(ex) is not null || connection?.SignIn == true && RemoteMcpServer.IsUnauthorized(ex) ? NotSignedIn(held.State, connection)
                : Failed(Lately(), connections.Tools.Explain(ex), Soon, LongestOutage);
        }
        finally
        {
            held.Release(end);
            _runs.TryRemove(document, out _);
        }
        return end?.NextAt ?? DateTimeOffset.UtcNow;

        EventState Lately() => DateTimeOffset.UtcNow - began > Steady ? held.State with { Failures = 0 } : held.State;
    }

    /// <summary>Takes a subscription for this process, unless it is stopped, another one has it, or another one had it since this one saw that it was due.</summary>
    private (EventState? Leased, DateTimeOffset? NotYet) Lease(IHostStore store, string document, OrgDeploymentRecord record, EventBindingEntry entry, bool signedIn)
    {
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? notYet = null;
        var leased = store.Update<EventState>(document, kept =>
        {
            notYet = null;
            if (kept?.Incarnation == record.InboxScope && kept.Generation > record.Generation) return null;
            var held = Current(kept, record, entry);
            if (!held.IsDue(now, signedIn))
            {
                notYet = held.NextAt;
                return null;
            }
            return held.StoppedBy is not null || held.LeasedTo != _me && held.LeasedUntil > now ? null : held with { LeasedTo = _me, LeasedUntil = now + _lease };
        });
        return (leased, notYet);
    }

    private SemaphoreSlim StreamsOf(OrgDeploymentRecord record) => _streams.GetOrAdd(_profile.OwnerOf(record.OrgId).Key, _ => new SemaphoreSlim(StreamsPerOwner, StreamsPerOwner));

    private static TimeSpan Jitter(TimeSpan wait) => wait * (1 + Random.Shared.NextDouble() / 5);

    private async Task ListenAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, Held held)
    {
        var tools = _profile.OwnerOf(record.OrgId).Connections.Tools;
        var secretsIncluded = _profile.LiveEvents(record)[name];
        var overHttp = entry.Source.Url is not null;
        await using var link = await WithinLeaseAsync(ct => tools.LinkAsync(secretsIncluded.Source, ct), held).ConfigureAwait(false);
        held.Save(held.State);
        var (type, headers) = await OfferedAsync().ConfigureAwait(false);
        var lookedAt = DateTimeOffset.UtcNow;

        var batch = PollBatch;
        if (type.Pushes)
            try
            {
                await FromPlaceAsync(lost => PushedAsync(record, name, entry, held, link, Subscription(lost), headers, lost)).ConfigureAwait(false);
                return;
            }
            // Not every place that MCP passes through lets a long answer pass.
            catch (Exception ex) when (type.Polls && (ex is TimeoutException || McpEvents.CodeOf(ex) is McpEvents.Unsupported or McpEvents.ResourceExhausted or (int)McpErrorCode.MethodNotFound)) { }
            // An event that is too large to be told can still be asked for. Otherwise it would be told again and again, and nothing after it.
            catch (TooMuchException) when (type.Polls) { batch = 5; }
        for (var pages = 1; ; pages++)
        {
            if (DateTimeOffset.UtcNow - lookedAt > LooksAgain)
            {
                (type, headers) = await OfferedAsync().ConfigureAwait(false);
                lookedAt = DateTimeOffset.UtcNow;
            }
            JsonObject answer = [];
            await FromPlaceAsync(async lost =>
            {
                held.Save(held.State);
                var asked = Subscription(lost);
                asked["maxEvents"] = batch;
                answer = await McpEvents.PollAsync(link, asked, headers, held.Stopped).ConfigureAwait(false);
                if (lost) answer["truncated"] = true;
            }).ConfigureAwait(false);
            var (before, events) = (held.State.Cursor, (answer["events"] as JsonArray ?? []).OfType<JsonObject>().ToList());
            foreach (var arrived in events) await DeliverAsync(record, name, entry, held, arrived).ConfigureAwait(false);
            Reached(held, answer, started: true);
            // A service that always promises more, and one that sends the same again, must not keep this busy.
            var more = EventMapper.Text(answer["hasMore"]) == "true";
            if (more && events.Count > 0 && held.State.Cursor != before && pages % PagesInARow != 0) continue;
            var wait = !more && answer["nextPollMs"] is JsonValue v && v.TryGetValue<double>(out var ms) && ms > 0 ? TimeSpan.FromMilliseconds(Math.Min(ms, LongestPoll.TotalMilliseconds)) : TimeSpan.Zero;
            for (var until = DateTimeOffset.UtcNow + Longer(wait, _interval ?? TimeSpan.FromSeconds(1)); until - DateTimeOffset.UtcNow is { Ticks: > 0 } left; held.Note(held.State))
                await Task.Delay(Shorter(left, Tick), held.Stopped).ConfigureAwait(false);
        }

        JsonObject Subscription(bool fromNow) => McpEvents.Subscription(type.Name, secretsIncluded.Arguments, fromNow ? null : held.State.Cursor);

        // It can have changed since the owner approved this, and an event that doesn't fit any more must not become a wrong message.
        async Task<(ConnectedEvent, IReadOnlyDictionary<string, string>?)> OfferedAsync()
        {
            var offered = await WithinLeaseAsync(ct => McpEvents.ListAsync(link, overHttp, ct), held).ConfigureAwait(false);
            if (EventSubscriptions.EventProblem(entry, offered) is { } problem) throw new InvalidOperationException(problem);
            var found = offered.First(e => e.Name == entry.Event);
            held.Save(held.State);
            return (found, overHttp ? McpEvents.Headers(found, secretsIncluded.Arguments) : null);
        }

        // A service may not take a place it gave earlier, after a move to another account for example. It is only given up when it answers without it.
        async Task FromPlaceAsync(Func<bool, Task> listen)
        {
            try { await listen(false).ConfigureAwait(false); }
            catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.InvalidParams && held.State.Cursor is not null) { await listen(true).ConfigureAwait(false); }
        }
    }

    /// <summary>Does something that a service can make slow, and gives up before another replica could take over.</summary>
    private async Task<T> WithinLeaseAsync<T>(Func<CancellationToken, Task<T>> work, Held held)
    {
        held.Save(held.State);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(held.Stopped);
        limit.CancelAfter(_checkLimit);
        try { return await work(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!held.Stopped.IsCancellationRequested) { throw new IOException("it did not answer in time."); }
    }

    /// <summary>Waits for something without leaving a timer behind when it is there first.</summary>
    internal static async Task<bool> IsDoneWithinAsync(Task task, TimeSpan wait, CancellationToken ct)
    {
        if (task.IsCompleted) return true;
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = await Task.WhenAny(task, Task.Delay(wait, enough.Token)).ConfigureAwait(false);
        await enough.CancelAsync().ConfigureAwait(false);
        return first == task;
    }

    private static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;
    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private async Task PushedAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, Held held, McpLink link, JsonObject subscription, IReadOnlyDictionary<string, string>? headers, bool lost)
    {
        subscription["heartbeatMs"] = (int)Tick.TotalMilliseconds;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(held.Stopped);
        var stream = link.StreamAsync("events/stream", subscription, headers, ending.Token).GetAsyncEnumerator(ending.Token);
        var (next, silence, confirmed) = (stream.MoveNextAsync().AsTask(), OpeningLimit, false);
        try
        {
            for (var heardAt = DateTimeOffset.UtcNow; ; )
            {
                if (!await IsDoneWithinAsync(next, Shorter(Tick, silence), held.Stopped).ConfigureAwait(false))
                {
                    held.Stopped.ThrowIfCancellationRequested();
                    if (DateTimeOffset.UtcNow - heardAt > silence) throw confirmed ? new IOException("it stopped answering.") : new TimeoutException();
                    held.Note(held.State);
                    continue;
                }
                if (!await next.ConfigureAwait(false)) return;
                heardAt = DateTimeOffset.UtcNow;
                var (method, about) = (stream.Current.Method, stream.Current.Params as JsonObject ?? []);
                switch (method)
                {
                    case "notifications/events/active":
                        confirmed = true;
                        silence = 3 * TimeSpan.FromMilliseconds(about["heartbeatMs"] is JsonValue v && v.TryGetValue<double>(out var ms) && ms > 0 ? Math.Min(ms, LongestHeartbeat.TotalMilliseconds) : 30_000);
                        if (lost) about["truncated"] = true;
                        Reached(held, about, started: true);
                        lost = false;
                        break;
                    case "notifications/events/event":
                        await DeliverAsync(record, name, entry, held, about).ConfigureAwait(false);
                        Reached(held, about, started: false);
                        break;
                    case "notifications/events/heartbeat":
                        Reached(held, about, started: false);
                        break;
                    case "notifications/events/terminated":
                        throw McpEvents.Ended(about);
                }
                // Also for messages that mean nothing here: they are no reason to let go, or to miss that it was paused.
                held.Note(held.State);
                held.Stopped.ThrowIfCancellationRequested();
                next = stream.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);
            try { await next.ConfigureAwait(false); }
            catch (Exception) { }
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>How far the service got. Everything before that is stored by now.</summary>
    private static void Reached(Held held, JsonObject about, bool started)
    {
        var now = DateTimeOffset.UtcNow;
        var cursor = about.Text("cursor");
        if (cursor?.Length > EventState.MaxCursorLength) throw new InvalidOperationException("its place in the events is too long to keep.");
        if (cursor is not null && held.HasSecret(cursor)) throw new InvalidOperationException("its place in the events has a stored secret in it, so it can't be kept.");
        var state = held.State;
        var skipped = started && state.Cursor is not null && EventMapper.Text(about["truncated"]) == "true";
        var next = state with
        {
            Cursor = started ? cursor : cursor ?? state.Cursor, CheckedAt = now, NextAt = null, Problem = null, NeedsSignIn = false, StartedAt = state.StartedAt ?? now,
            Forgets = started ? cursor is null : state.Forgets, MayHaveMissedAt = skipped ? now : state.MayHaveMissedAt
        };
        if (started && (state.StartedAt is null || state.Problem is not null || skipped)) held.Save(next);
        else held.Note(next);
        held.Stopped.ThrowIfCancellationRequested();
    }

    /// <summary>Stores one event as a message of the organization. Waits while the organization has no room for it.</summary>
    private async Task DeliverAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, Held held, JsonObject arrived)
    {
        JsonObject occurrence;
        string? unreadable = null;
        // An answer can't carry a secret into the organization's state, history or messages.
        try { occurrence = (JsonObject)new SourceResult(McpEvents.Occurrence(arrived), "").Redacted(_profile.OwnerOf(record.OrgId).Connections.RedactorFor(record)).Data!; }
        // A name that is there twice is found out only when it is looked at.
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { (occurrence, unreadable) = ([], $"It couldn't be read: {ex.GetType().Name}."); }
        if (unreadable is null && held.State.IsToIgnore(entry, occurrence)) return;
        while (true)
        {
            // Somebody may have paused or changed it, here or through another replica.
            held.Save(held.State);
            held.Stopped.ThrowIfCancellationRequested();
            if (!await IsCurrentAsync(record, held.Stopped).ConfigureAwait(false) || await _resolve(record.OrgId, held.Stopped).ConfigureAwait(false) is not { } org) throw new OperationCanceledException();
            var now = DateTimeOffset.UtcNow;
            var (route, schema) = EventSubscriptions.RouteOf(org.Engine.ActiveBundle.Spec, name, entry);
            var found = unreadable is null ? held.State.Hear(entry, occurrence, schema) : new(EventState.Hash($"unreadable\n{now:O}"), null, unreadable);
            var before = held.State with { Recent = held.State.Recent.Where(t => t > now.AddHours(-1)).ToList() };
            var next = await SendAsync(entry, before, [found], new SourceResult(null, ""), now, Sender(org, route, name, held.Stopped)).ConfigureAwait(false);
            if (next.StoppedBy is not null && next.Cursor is null && next.Forgets) next = next with { MayHaveMissedAt = now };
            held.Save(next with { NextAt = null });
            held.Stopped.ThrowIfCancellationRequested();
            var done = next.Heard.Contains(found.Key);
            // What is skipped doesn't count as a message, so this is what limits how fast a service can send it.
            if (!done || found.Payload is null) await Task.Delay(done ? TimeSpan.FromMilliseconds(50) : Shorter(Busy, Soon), held.Stopped).ConfigureAwait(false);
            if (done) return;
        }
    }

    // ---------------------------------------------------------------- resources that change

    /// <summary>
    /// Waits to be told that a resource changed, and has it checked at once. It is still checked on its timer, because a
    /// notice can get lost. Problems here are not shown for the same reason.
    /// </summary>
    private async Task<DateTimeOffset> WatchAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, CancellationToken stopping)
    {
        // Half of the connections are left for events, which have no timer to fall back on.
        var place = StreamsOf(record);
        // Watchers for the same owner can start together. Only one may take the last watch slot.
        lock (place)
        {
            if (place.CurrentCount <= StreamsPerOwner / 2 || !place.Wait(0)) return DateTimeOffset.UtcNow + Busy;
        }
        try { return await WatchInPlaceAsync(record, name, entry, stopping).ConfigureAwait(false); }
        finally { place.Release(); }
    }

    private async Task<DateTimeOffset> WatchInPlaceAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, CancellationToken stopping)
    {
        var (store, document, tools) = (StoreOf(record.OrgId), DocumentOf(record.OrgId, name), _profile.OwnerOf(record.OrgId).Connections.Tools);
        var signedInAt = tools.ForSource(entry.Source)?.UpdatedAt;
        // Another account's changes come over another connection.
        bool Hold() => tools.ForSource(entry.Source) is { Status: ToolConnection.Connected, TellsUpdates: true } connection && connection.UpdatedAt == signedInAt && store.Update<EventState>(document, kept => kept is null || !IsFor(kept, record, entry) || kept.StoppedBy is not null
            || kept.WatchedBy != _me && kept.WatchedUntil > DateTimeOffset.UtcNow ? null : kept with { WatchedBy = _me, WatchedUntil = DateTimeOffset.UtcNow + _lease }) is not null;
        if (!Hold()) return DateTimeOffset.UtcNow + Busy;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var key = document + Watching;
        _runs[key] = new(record, stop);
        // However often it is told, there is one thing to do.
        var signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void Changed() => signal.Writer.TryWrite(true);
        var (began, link, telling) = (DateTimeOffset.UtcNow, default(McpLink), Task.CompletedTask);
        try
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                limit.CancelAfter(_checkLimit);
                link = await tools.LinkAsync(_profile.LiveEvents(record)[name].Source, limit.Token, forUpdates: true).ConfigureAwait(false);
            }
            // Connecting can take most of the time this was held for.
            if (!Hold()) return DateTimeOffset.UtcNow + Busy;
            telling = link.HasListen ? ToldAsync(link, entry.Resource!, Changed, stop.Token) : SubscribedAsync(link, entry.Resource!, Changed, stop.Token);
            for (var told = signal.Reader.WaitToReadAsync(stop.Token).AsTask(); !telling.IsCompleted; )
            {
                await Task.WhenAny(telling, told, Task.Delay(Tick, stop.Token)).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (!Hold()) return DateTimeOffset.UtcNow + Busy;
                if (!told.IsCompleted) continue;
                signal.Reader.TryRead(out _);
                store.Update<EventState>(document, kept => kept is null ? null : kept with { NextAt = null, Woken = kept.LeasedTo is not null });
                _quietUntil.TryRemove(document, out _);
                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token).ConfigureAwait(false);
                told = signal.Reader.WaitToReadAsync(stop.Token).AsTask();
            }
            await telling.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return DateTimeOffset.UtcNow; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[aorg-server] {record.OrgId} isn't told about changes for [events.{name}], and only checks on its timer: {tools.Explain(ex)}");
        }
        finally
        {
            _runs.TryRemove(key, out _);
            await stop.CancelAsync().ConfigureAwait(false);
            // A service that doesn't answer a goodbye isn't waited for.
            foreach (var ending in new[] { telling, link?.DisposeAsync().AsTask() ?? Task.CompletedTask })
                try { await ending.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
            store.Update<EventState>(document, kept => kept?.WatchedBy != _me ? null : kept with { WatchedBy = null, WatchedUntil = null });
        }
        var failures = _watchFailures[key] = DateTimeOffset.UtcNow - began > Steady ? 1 : _watchFailures.GetValueOrDefault(key) + 1;
        return DateTimeOffset.UtcNow + Jitter(Shorter(Soon * Math.Pow(2, Math.Min(failures, 10)), LongestOutage));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _watchFailures = new(StringComparer.Ordinal);

    private static async Task ToldAsync(McpLink link, string uri, Action changed, CancellationToken ct)
    {
        var wanted = new JsonObject { ["notifications"] = new JsonObject { ["resourceSubscriptions"] = new JsonArray(uri) } };
        await foreach (var message in link.StreamAsync("subscriptions/listen", wanted, null, ct).ConfigureAwait(false))
            // The first message confirms it. What changed before that wasn't told.
            if (message.Method is "notifications/subscriptions/acknowledged" or NotificationMethods.ResourceUpdatedNotification) changed();
    }

    private static async Task SubscribedAsync(McpLink link, string uri, Action changed, CancellationToken ct)
    {
        await using var subscription = await link.Client.SubscribeToResourceAsync(uri, (_, _) => { changed(); return default; }, cancellationToken: ct).ConfigureAwait(false);
        changed();
        await link.Client.Completion.WaitAsync(ct).ConfigureAwait(false);
    }
}
