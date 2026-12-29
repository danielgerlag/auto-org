using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// Reads what live organizations listen to, and sends them what is new through the same door as `send_work`. A place is saved
/// only after its messages are stored, so a crash repeats a check and the inbox drops what it already has. With several
/// replicas, whoever holds a subscription's lease does the check.
/// </summary>
internal sealed partial class EventListener
{
    private const int AtOncePerOwner = 4;
    // A check gives up before its lease ends, so two never run at the same time.
    private readonly TimeSpan _checkLimit, _lease;
    private static readonly TimeSpan Busy = TimeSpan.FromSeconds(10), LongestWait = TimeSpan.FromHours(1);
    private static readonly string[] NoRoom = ["lane_full", "scope_full", "inbox_unavailable", "shutting_down"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DesktopProfile _profile;
    private readonly IOrgRegistryStore _registry;
    private readonly Func<string, CancellationToken, Task<DesktopOrg?>> _resolve;
    private readonly WebApplication _app;
    private readonly string _me;
    private readonly TimeSpan _round;
    private readonly TimeSpan? _interval;
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _quietUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _places = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (OrgDeploymentRecord Record, OrgBindingsConfig? Bindings)> _parsed = new(StringComparer.Ordinal);

    public EventListener(DesktopProfile profile, IOrgRegistryStore registry, Func<string, CancellationToken, Task<DesktopOrg?>> resolve, WebApplication app)
    {
        (_profile, _registry, _resolve, _app) = (profile, registry, resolve, app);
        // A computer has one host at a time, so a lease that is still held there belonged to one that crashed.
        _me = profile.Hosted is null ? "this computer" : Guid.NewGuid().ToString("N");
        var testing = profile.Hosted?.Options.IsLocal ?? DesktopFiles.IsCustomHome;
        _interval = testing && double.TryParse(Environment.GetEnvironmentVariable("AORG_EVENTS_INTERVAL_MS"), out var ms) ? TimeSpan.FromMilliseconds(ms) : null;
        (_checkLimit, _lease) = _interval is null ? (TimeSpan.FromSeconds(75), TimeSpan.FromSeconds(90)) : (TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12));
        _round = _interval is null && profile.Hosted is not null ? TimeSpan.FromSeconds(5) : _interval is null ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(200);
    }

    private static string DocumentOf(string orgId, string name) => $"events/{orgId}.{name}";
    private IHostStore StoreOf(string orgId) => _profile.OwnerOf(orgId).Store;
    private static bool Listens(OrgDeploymentRecord record) => record is { Status: "active", IsDraft: false };

    /// <summary>False when it was changed, stopped or deleted since it was read.</summary>
    private async Task<bool> IsCurrentAsync(OrgDeploymentRecord record, CancellationToken ct)
        => await _registry.GetAsync(record.OrgId, ct) is { } current && Listens(current) && current.Generation == record.Generation && current.Incarnation == record.Incarnation;

    private OrgBindingsConfig? BindingsOf(OrgDeploymentRecord record)
    {
        if (_parsed.TryGetValue(record.OrgId, out var known) && known.Record.Generation == record.Generation && known.Record.Incarnation == record.Incarnation) return known.Bindings;
        var bindings = string.IsNullOrWhiteSpace(record.BindingsToml) ? null : _profile.ParseDeployedBindings(record.BindingsToml);
        _parsed[record.OrgId] = (record, bindings);
        return bindings;
    }

    // ---------------------------------------------------------------- when

    public void Start(CancellationToken stopping) => _ = Task.Run(async () =>
    {
        for (var round = 0; !stopping.IsCancellationRequested; round++)
            try
            {
                await Task.Delay(_round, stopping);
                var records = await _registry.ListAsync(stopping);
                EndStale(records);
                foreach (var record in records.Where(Listens)) Look(record, stopping);
                if (round % 60 == 0) Forget(records);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex) { Console.Error.WriteLine($"[aorg-server] could not look for events: {ex.Message}"); }
    }, CancellationToken.None);

    /// <summary>Waits a moment for what is ending, so that programs don't outlive the host.</summary>
    public void Finish()
    {
        try { Task.WhenAll(_running.Values).Wait(TimeSpan.FromSeconds(4)); }
        catch (AggregateException) { }
    }

    private void Look(OrgDeploymentRecord record, CancellationToken stopping)
    {
        try
        {
            foreach (var (name, entry) in BindingsOf(record)?.Events ?? new Dictionary<string, EventBindingEntry>())
            {
                var document = DocumentOf(record.OrgId, name);
                Begin(document, entry.Event is null ? () => CheckAsync(record, name, entry, stopping) : () => ReceiveAsync(record, name, entry, stopping));
                if (entry.Resource is not null) Begin(document + Watching, () => WatchAsync(record, name, entry, stopping), LongestOutage);
            }

            void Begin(string key, Func<Task<DateTimeOffset>> work, TimeSpan? longest = null)
            {
                if (_quietUntil.TryGetValue(key, out var until) && until > DateTimeOffset.UtcNow || !_running.TryAdd(key, Task.CompletedTask)) return;
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _running[key] = Task.Run(async () =>
                {
                    await started.Task;
                    try { _quietUntil[key] = Earlier(await work(), DateTimeOffset.UtcNow + (longest ?? (_interval is null ? TimeSpan.FromSeconds(15) : _round))); }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        _quietUntil[key] = DateTimeOffset.UtcNow + Busy;
                        Console.Error.WriteLine($"[aorg-server] could not listen to {key}: {_profile.OwnerOf(record.OrgId).Connections.Redactor.Redact(ex.Message)}");
                    }
                    finally { _running.TryRemove(key, out _); }
                }, CancellationToken.None);
                started.SetResult();
            }
        }
        // One organization that can't be read must not stop the others from listening.
        catch (Exception ex) when (ex is OrgBindingsValidationException or InvalidOperationException or FormatException)
        {
            Console.Error.WriteLine($"[aorg-server] could not read what {record.OrgId} listens to: {ex.Message}");
        }
    }

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>Drops what was kept for subscriptions that no longer exist. A stopped organization's is what gets moved.</summary>
    private void Forget(IReadOnlyList<OrgDeploymentRecord> records)
    {
        // Also of people who have no organization left.
        foreach (var owner in _profile.Hosted is { } hosted ? hosted.Database.OwnersWith("events/").Select(hosted.Owner) : [_profile.Owner])
            foreach (var document in owner.Store.List("events/"))
            {
                var (orgId, name) = document.Name["events/".Length..].Split('.', 2) is [var o, var n] ? (o, n) : ("", "");
                var record = records.FirstOrDefault(r => r.OrgId == orgId);
                if (record is null || !record.IsStopped && BindingsOf(record)?.Events.ContainsKey(name) != true) owner.Store.Delete(document.Name);
            }
    }

    // ---------------------------------------------------------------- one check

    private static EventState Fresh(OrgDeploymentRecord record, EventBindingEntry entry) => new(record.InboxScope, EventState.SourceOf(entry)) { Epoch = Guid.NewGuid().ToString("N"), Generation = record.Generation };

    private static bool IsFor(EventState kept, OrgDeploymentRecord record, EventBindingEntry entry) => kept.Incarnation == record.InboxScope && kept.Source == EventState.SourceOf(entry);

    private static EventState Current(EventState? kept, OrgDeploymentRecord record, EventBindingEntry entry)
        => kept is not null && IsFor(kept, record, entry)
            ? kept with { Generation = Math.Max(kept.Generation, record.Generation) } : Fresh(record, entry);

    /// <summary>Checks a subscription if it is due. Returns when to look again.</summary>
    private async Task<DateTimeOffset> CheckAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, CancellationToken stopping)
    {
        var (store, document, connections) = (StoreOf(record.OrgId), DocumentOf(record.OrgId, name), _profile.OwnerOf(record.OrgId).Connections);
        var state = Current(store.TryRead<EventState>(document), record, entry);
        var now = DateTimeOffset.UtcNow;
        var every = _interval ?? entry.Every;
        if (state.StoppedBy is not null) return DateTimeOffset.MaxValue;
        var connection = connections.Tools.ForSource(entry.Source);
        var signedIn = connection is { Status: ToolConnection.Connected };
        if (!state.IsDue(now, signedIn)) return state.NextAt!.Value;

        var place = _places.GetOrAdd(_profile.OwnerOf(record.OrgId).Key, _ => new SemaphoreSlim(AtOncePerOwner, AtOncePerOwner));
        await place.WaitAsync(stopping);
        try
        {
            // Waiting for a place can take minutes.
            if (!await IsCurrentAsync(record, stopping)) return DateTimeOffset.UtcNow;
            now = DateTimeOffset.UtcNow;
            var (leased, notYet) = Lease(store, document, record, entry, signedIn);
            if (leased is null) return notYet ?? now + Busy;
            state = leased with { Woken = false };
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            limit.CancelAfter(_checkLimit);
            EventState next;
            try { next = signedIn ? await ReadAsync(record, name, entry, state, every, limit.Token) : NotSignedIn(state, connection); }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                next = ReconnectException.In(ex) is not null ? NotSignedIn(state, connection) : Failed(state, connections.Tools.Explain(ex), every);
            }
            store.Update<EventState>(document, kept => kept?.LeasedTo != _me ? null : next.Over(kept));
            return store.TryRead<EventState>(document)?.NextAt ?? now;
        }
        finally { place.Release(); }
    }

    private static EventState NotSignedIn(EventState state, ToolConnection? connection) => state with
    {
        NeedsSignIn = true, NextAt = DateTimeOffset.UtcNow + Busy,
        Problem = connection is null ? "The service isn't connected any more." : $"You have to sign in to {connection.Name} again."
    };

    /// <summary>Tries again later and later, but at least once an hour. What appears meanwhile is still new then.</summary>
    private static EventState Failed(EventState state, string? problem, TimeSpan every, TimeSpan? longest = null)
    {
        var wait = TimeSpan.FromTicks(Math.Min(every.Ticks << Math.Min(state.Failures, 10), Math.Max(every.Ticks, (longest ?? LongestWait).Ticks)));
        if (longest is not null) wait = Jitter(wait);
        return state with { CheckedAt = DateTimeOffset.UtcNow, Failures = state.Failures + 1, Problem = problem, NextAt = DateTimeOffset.UtcNow + wait };
    }

    private async Task<EventState> ReadAsync(OrgDeploymentRecord record, string name, EventBindingEntry entry, EventState state, TimeSpan every, CancellationToken ct)
    {
        var connections = _profile.OwnerOf(record.OrgId).Connections;
        var secretsIncluded = _profile.LiveEvents(record)[name];
        var result = await connections.Tools.ReadAsync(secretsIncluded.Source, entry.Tool, entry.Resource, secretsIncluded.Arguments, ct);
        // It could have been changed or stopped while the service took its time.
        if (!await IsCurrentAsync(record, ct) || await _resolve(record.OrgId, ct) is not { } org) return state with { NextAt = DateTimeOffset.UtcNow };
        // As with tools: an answer can't carry a secret into the organization's state, history or messages.
        result = result.Redacted(connections.RedactorFor(record));
        var now = DateTimeOffset.UtcNow;
        var (route, schema) = EventSubscriptions.RouteOf(org.Engine.ActiveBundle.Spec, name, entry);
        var (next, found) = EventState.Compare(entry, state, result, schema, now);
        next = next with { CheckedAt = now, NextAt = now + every, Recent = next.Recent.Where(t => t > now.AddHours(-1)).ToList() };

        return await SendAsync(entry, next, found, result, now, Sender(org, route, name, ct));
    }

    private Func<JsonObject, Task<JsonObject?>> Sender(DesktopOrg org, McpServerToolEntry route, string name, CancellationToken ct)
    {
        var gateway = DesktopApi.Gateway(_app, _profile, org, 0);
        var routeName = McpGateway.RouteName(route.Sender, route.Message, route.Target);
        return async message => (await gateway.InvokeAsync(routeName, message, $"event:{name}", ct).ConfigureAwait(false))?["structuredContent"] as JsonObject;
    }

    /// <summary>Sends what is new, in the order it was listed. Stops where the limit or a full inbox says so; the rest is still new next time.</summary>
    internal static async Task<EventState> SendAsync(EventBindingEntry entry, EventState next, IReadOnlyList<EventState.Found> found, SourceResult result, DateTimeOffset now, Func<JsonObject, Task<JsonObject?>> send)
    {
        foreach (var item in found)
        {
            if (item.Payload is null)
            {
                next = next.After(item, entry, result, now).Skipping(item.Skip!, now);
                continue;
            }
            if (next.Recent.Count >= entry.MaxPerHour) return next with { StoppedBy = EventState.OverLimit, StoppedAt = now };
            item.Payload[McpGateway.IdempotencyArgument] = next.MessageKey(item);
            // The gateway checks what was parsed, as it is when it comes from outside.
            var answer = await send((JsonObject)JsonNode.Parse(item.Payload.ToJsonString())!).ConfigureAwait(false);
            var code = answer?.Text("code");
            if (answer is null || answer.Text("status") == "rejected" && NoRoom.Contains(code)) return next with { NextAt = now + Busy };
            next = next.After(item, entry, result, now);
            // The same key with other content: it was sent before a crash, and changed since.
            if (code == "idempotency_conflict") continue;
            next = answer.Text("receipt_id") is not null ? next.Sent(now) : next.Skipping($"{entry.Message} was refused: {answer.Text("error") ?? "no reason given"}", now);
        }
        return next;
    }

    // ---------------------------------------------------------------- moving

    public static IReadOnlyDictionary<string, EventState> Pack(IHostStore store, string orgId)
        => store.List($"events/{orgId}.").OrderBy(d => d.Name, StringComparer.Ordinal)
            .ToDictionary(d => d.Name[$"events/{orgId}.".Length..], d => d.As<EventState>() with { Incarnation = "", LeasedTo = null, LeasedUntil = null, WatchedBy = null, WatchedUntil = null, Problem = null, NeedsSignIn = false }, StringComparer.Ordinal);

    /// <summary>Replaces what an interrupted attempt left. Only what the organization listens to is taken in.</summary>
    public static void Unpack(IHostStore store, OrgDeploymentRecord record, OrgBindingsConfig? bindings, IReadOnlyDictionary<string, EventState> states)
    {
        foreach (var (name, state) in states)
            if (bindings?.Events.ContainsKey(name) == true) store.Update<EventState>(DocumentOf(record.OrgId, name), _ => state.ArrivedIn(record, DateTimeOffset.UtcNow));
    }

    // ---------------------------------------------------------------- what people see and do

    /// <summary>The state of everything an organization listens to.</summary>
    public IReadOnlyList<object> Describe(OrgDeploymentRecord record)
        => (BindingsOf(record)?.Events ?? new Dictionary<string, EventBindingEntry>()).Select(e =>
        {
            var state = Current(StoreOf(record.OrgId).TryRead<EventState>(DocumentOf(record.OrgId, e.Key)), record, e.Value);
            return (object)new
            {
                name = e.Key, from = EventSubscriptions.Address(e.Value), reads = e.Value.Reads, often = EventSubscriptions.Often(e.Value), told = e.Value.Event is not null, state.Forgets, message = e.Value.Message,
                state = !Listens(record) ? record.IsDraft ? "draft" : "org_paused" : state.StoppedBy ?? (state.Problem is not null ? "problem" : state.StartedAt is null ? "starting" : "listening"),
                state.Problem, state.NeedsSignIn, state.Delivered, state.CheckedAt, state.LastEventAt, state.MayHaveMissedAt, state.StoppedAt, limit = e.Value.MaxPerHour,
                skipped = state.Skipped.AsEnumerable().Reverse().Take(5)
            };
        }).ToList();

    public IEnumerable<DesktopNotice> Notices(OrgDeploymentRecord record)
    {
        if (!Listens(record)) yield break;
        foreach (var (name, entry) in BindingsOf(record)?.Events ?? new Dictionary<string, EventBindingEntry>())
        {
            var state = Current(StoreOf(record.OrgId).TryRead<EventState>(DocumentOf(record.OrgId, name)), record, entry);
            var (org, id) = (DesktopNotifier.Plain(record.OrgName), $"{record.OrgId}/{name}");
            if (state.StoppedBy == EventState.OverLimit)
                yield return new($"events/{id}/{state.StoppedAt?.ToUnixTimeMilliseconds()}", "Stopped listening", $"{org} got more than {entry.MaxPerHour} messages in an hour from {name}, so it stopped listening.", DesktopConnections.Page);
            else if (state.NeedsSignIn)
                yield return new($"sign-in/{id}/{_profile.OwnerOf(record.OrgId).Connections.Tools.ForSource(entry.Source)?.UpdatedAt.ToUnixTimeMilliseconds()}", "Sign in again", $"{org} can't listen to {name} until you sign in again.", DesktopConnections.Page);
        }
    }

    public void Map(Func<HttpContext, HostOwner> of, Func<HttpContext, bool> approved, Action<HttpContext, string, object> audit)
        => _app.MapPost("/desktop/orgs/{orgId}/events/{name}/{action}", async (string orgId, string name, string action, HttpContext ctx, CancellationToken ct) =>
        {
            if ((await of(ctx).OrgsAsync(ct)).FirstOrDefault(o => o.OrgId == orgId) is not { } record || BindingsOf(record)?.Events.GetValueOrDefault(name) is not { } entry)
                return Results.Json(new { ok = false, code = "unknown_event", error = $"'{orgId}' doesn't listen to anything named '{name}'." }, statusCode: 404);
            var now = DateTimeOffset.UtcNow;
            var refused = false;
            StoreOf(orgId).Update<EventState>(DocumentOf(orgId, name), kept =>
            {
                var state = Current(kept, record, entry);
                // Something went wrong that an AI app may have caused, so only the owner starts it again.
                refused = action == "resume" && state.StoppedBy == EventState.OverLimit && !approved(ctx);
                return refused ? null : action switch
                {
                    "pause" => state with { StoppedBy = state.StoppedBy ?? EventState.Paused, StoppedAt = state.StoppedAt ?? now },
                    "resume" => state.Resumed(),
                    _ => state with { NextAt = null }
                };
            });
            if (refused) return Results.Json(new { ok = false, code = "owner_required", error = "It stopped because too much arrived. Starting it again needs your passkey." }, statusCode: 403);
            foreach (var key in new[] { DocumentOf(orgId, name), DocumentOf(orgId, name) + Watching })
            {
                End(key);
                _quietUntil.TryRemove(key, out _);
            }
            audit(ctx, $"events_{action}", new { org = of(ctx).Outside(orgId), name });
            return Results.Json(new { ok = true, events = Describe(record) }, Json);
        });
}
