using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Verify;

namespace AutoOrg.Server;

/// <summary>
/// An organization with its state, packed to go to another host. It holds no secrets and no passkeys, and nothing in it is
/// believed: whoever opens it checks that every part fits what the organization's own source declares.
/// </summary>
internal sealed record OrgParcel(int Version, string Title, string ToolMode, bool Paused, string Source, string? Bindings,
    IReadOnlyList<JsonElement> Actors, IReadOnlyList<OrgParcel.Reminder> Reminders, IReadOnlyList<DeferredRoleTaskRecord> Tasks,
    IReadOnlyList<OrgParcel.Thread> Threads, IReadOnlyList<FlightEvent> Flights, int FailedDeliveries)
{
    /// <summary>What it already heard, so nothing is heard again. Absent from older versions of aorg.</summary>
    public IReadOnlyDictionary<string, EventState> Events { get; init; } = new Dictionary<string, EventState>();

    public sealed record Reminder(string Actor, string Key, string Name, string CorrelationId, DateTimeOffset DueAt, long? PeriodMs);
    public sealed record Thread(string Agent, string Key, JsonElement Session);
    public sealed record Contents(OrgParcel Parcel, OrgBundle Bundle, IReadOnlyList<ActorPersistedEntry> Actors);

    private const int CurrentVersion = 1, MaxUnpackedBytes = 16 * 1024 * 1024, MaxPackedBytes = 2_750_000;
    private const int MaxItems = 20_000, MaxTasks = 1_000, MaxFlights = 2_000, MaxKeyLength = 1_000;
    private const string Processed = "__agent_processed__:";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---------------------------------------------------------------- packing

    /// <summary>Why this organization can't be moved yet, or null.</summary>
    public static string? Problem(OrgDeploymentRecord org)
    {
        var spec = AorgParser.ParseSelfContained(org.RawAorgSource);
        return org.RequiresFreshState ? "its conservation rules tie it to where it was created"
            : spec.Memories.Count > 0 || spec.Agents.Any(a => a.PrivateMemoryDecls.Count > 0) ? "it has memory, which can't be moved yet"
            : spec.Messages.Any(OrgFile.HasFileFields) ? "it takes files, which can't be moved yet"
            : null;
    }

    /// <summary>Reads an organization that no longer runs, until reading it twice gives the same: a last turn may still have been finishing.</summary>
    public static async Task<string> PackAsync(DesktopProfile profile, OrgDeploymentRecord org, CancellationToken ct)
    {
        var last = "";
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var packed = await ReadAsync(profile, org, ct).ConfigureAwait(false);
            if (packed == last) return packed;
            last = packed;
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException($"{org.OrgName} keeps changing although it was stopped.");
    }

    private static async Task<string> ReadAsync(DesktopProfile profile, OrgDeploymentRecord org, CancellationToken ct)
    {
        var spec = AorgParser.ParseSelfContained(org.RawAorgSource);
        var (scope, directory) = (profile.StateScope(org), profile.ScopeDirectory(org));
        var entries = await new NamespacedActorStateStore(scope, ActorStateStoreFactory.Create(profile.HostBindings.Actors, directory, profile.Plugins))
            .LoadAllAsync(spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal), ct).ConfigureAwait(false);
        if (entries.Any(e => e.PendingBatches.Any(b => !b.Dead))) throw new InvalidOperationException($"{org.OrgName} still has work in progress. Try again when it is finished.");
        var reminders = await new NamespacedReminderStore(scope, ReminderStoreFactory.Create(profile.HostBindings.Actors, directory, null, profile.Plugins)).ListActiveAsync(ct: ct).ConfigureAwait(false);
        var tasks = await new JsonFileDeferredRoleTaskStore(DesktopProfile.ActorsDirectoryIn(profile.DataDirectory)).ListAsync(scope, ct).ConfigureAwait(false);
        if (tasks.Any(t => t.Resolving)) throw new InvalidOperationException($"{org.OrgName} is still handling an answer. Try again in a moment.");
        var threads = AgentThreadStoreFactory.Create(profile.HostBindings.Threads, directory, profile.Plugins);
        var kept = new List<Thread>();
        foreach (var agent in spec.Agents.SelectMany(a => new[] { a.Name, Processed + a.Name }))
            foreach (var key in threads.ListThreadKeys(agent))
                if (await threads.LoadAsync(agent, key, ct).ConfigureAwait(false) is { } session) kept.Add(new(agent, key, session));
        return JsonSerializer.Serialize(new OrgParcel(CurrentVersion, org.OrgName, org.ToolMode ?? OrgDeploymentRecord.DraftMode, org.Status == "paused", org.RawAorgSource, org.BindingsToml,
            entries.OrderBy(e => e.ActorName, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => JsonSerializer.Deserialize<JsonElement>(ActorStateCodec.SerializeEntry(e with { PendingBatches = [] }))).ToList(),
            reminders.Select(r => new Reminder(r.ActorName, r.Key, r.ReminderName, r.CorrelationId, r.NextDueAt, r.Period is { } period ? (long)period.TotalMilliseconds : null))
                .OrderBy(r => r.Actor, StringComparer.Ordinal).ThenBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ToList(),
            tasks.OrderBy(t => t.TaskId, StringComparer.Ordinal).Select(t => t with { Scope = "" }).ToList(), kept,
            FlightJournal.Read(Path.Combine(directory, "flights.jsonl")).TakeLast(MaxFlights).ToList(), entries.Sum(e => e.PendingBatches.Count(b => b.Dead)))
            { Events = EventListener.Pack(profile.OwnerOf(org.OrgId).Store, org.OrgId) }, Json);
    }

    public static string Hash(string parcel) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(parcel)));

    /// <summary>Small enough for one request.</summary>
    public static string Compress(string parcel)
    {
        var plain = Encoding.UTF8.GetBytes(parcel);
        using var packed = new MemoryStream();
        using (var zip = new GZipStream(packed, CompressionLevel.SmallestSize, leaveOpen: true)) zip.Write(plain);
        return plain.Length <= MaxUnpackedBytes && packed.Length <= MaxPackedBytes ? Convert.ToBase64String(packed.ToArray())
            : throw new InvalidOperationException("The organization has too much stored data to move.");
    }

    // ---------------------------------------------------------------- unpacking

    public static string Decompress(string packed, string sha256)
    {
        try
        {
            using var zip = new GZipStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress);
            using var plain = new MemoryStream();
            var buffer = new byte[64 * 1024];
            // A few bytes can unpack to gigabytes, so this stops at the limit instead of checking afterwards.
            for (int read; (read = zip.Read(buffer)) > 0; plain.Write(buffer, 0, read))
                if (plain.Length + read > MaxUnpackedBytes) throw new ArgumentException("The organization has too much stored data.");
            var parcel = Encoding.UTF8.GetString(plain.ToArray());
            return Hash(parcel) == sha256 ? parcel : throw new ArgumentException("The organization arrived damaged.");
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException) { throw new ArgumentException("The organization arrived damaged."); }
    }

    /// <summary>Checks everything and returns it typed. Throws <see cref="ArgumentException"/> with the first thing that doesn't fit.</summary>
    public static Contents Open(string json, DesktopProfile profile)
    {
        static Exception No(string what) => new ArgumentException($"The organization can't be taken in: {what}.");
        static void Require(bool holds, string what) { if (!holds) throw No(what); }
        try
        {
            var parcel = JsonSerializer.Deserialize<OrgParcel>(json, Json) ?? throw No("it is empty");
            Require(parcel.Version == CurrentVersion, "it comes from a version of aorg this server doesn't know");
            Require(parcel is { Source: not null, Title: not null, Actors: not null, Reminders: not null, Tasks: not null, Threads: not null, Flights: not null }, "parts are missing");
            Require(parcel.Events is { Count: <= EventBindingEntry.MaxPerOrganization } && parcel.Events.Values.All(e => e is { IsWhole: true }), "what it listened to can't be read");
            Require(parcel.ToolMode is OrgDeploymentRecord.DraftMode or OrgDeploymentRecord.LiveMode, "it is neither a draft nor live");
            Require(parcel.Actors.Count + parcel.Reminders.Count + parcel.Threads.Count <= MaxItems && parcel.Tasks.Count <= MaxTasks && parcel.Flights.Count <= MaxFlights, "it has too much stored data");
            // The same checks as for source that somebody just wrote.
            var (bundle, _) = DeploymentRequests.ParseBundle(new JsonObject { ["aorgSource"] = parcel.Source }, ProofPolicy.DevBfs, ProofTrustOptions.None);
            var spec = bundle.Spec;
            Require(Problem(new OrgDeploymentRecord("x", 0, "", "", "", "", "", "", parcel.Source, null, default)) is null, "it uses something that can't be moved yet");
            var bindings = string.IsNullOrWhiteSpace(parcel.Bindings) ? null : profile.ParseDeployedBindings(parcel.Bindings);
            if (parcel.ToolMode == OrgDeploymentRecord.LiveMode && ConsentSummary.NotForLive(spec, bindings) is { } refused) throw No($"it is live, and {refused}");

            var actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
            var entries = parcel.Actors.Select(a => ActorStateCodec.DeserializeEntry(a.GetRawText(), actors) ?? throw No("it has state for a part that isn't in its source")).ToList();
            Require(entries.All(e => e.PendingBatches.Count == 0), "it brings work that was already under way");
            Require(entries.All(e => e.Key.Length <= MaxKeyLength && e.State.Fields.Keys.All(f => actors[e.ActorName].StateFields.Any(s => s.Name == f))), "its state doesn't match its source");
            Require(entries.Select(e => (e.ActorName, e.Key)).Distinct().Count() == entries.Count, "it has two states for one thing");
            Require(entries.SelectMany(e => e.State.StashedEnvelopes.Select(s => (e.ActorName, Envelope: s))).All(s => s.Envelope.Target == s.ActorName && actors[s.ActorName].Handlers.Any(h => h.MsgType == s.Envelope.MsgType)), "it holds messages its source doesn't declare");
            Require(parcel.Reminders.All(r => actors.TryGetValue(r.Actor, out var actor) && r.Key.Length <= MaxKeyLength && actor.Handlers.Any(h => h.HandlerKind == "reminder" && h.MsgType == OrgStepKernel.ReminderMsgType(r.Name))
                && r.PeriodMs is null or > 0), "it has a reminder its source doesn't declare");
            Require(parcel.Threads.All(t => spec.Agents.Any(a => t.Agent == a.Name || t.Agent == Processed + a.Name) && t.Key.Length <= MaxKeyLength), "it has a conversation of an agent that isn't in its source");
            var tasks = parcel.Tasks.Select(t => t with
            {
                // What the person deciding reads comes from the source, not from whoever packed this.
                Schema = spec.RoleTaskDecls.FirstOrDefault(d => d.Name == t.TaskName) is { } declared ? RoleTaskCodec.BuildSchema(spec, declared) : throw No("it waits for a decision its source doesn't declare")
            }).ToList();
            Require(tasks.All(t => t is { Resolving: false, ClaimedResponseJson: null, TaskId.Length: > 0 and <= 200 } && spec.Roles.Any(r => r.Name == t.RoleName) && actors.ContainsKey(t.ActorName) && t.ActorKey.Length <= MaxKeyLength),
                "it waits for a decision its source doesn't declare");
            return new(parcel with { Tasks = tasks }, bundle, entries);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException or OrgBindingsValidationException or OrgValueTypeException
            or OrgBundleIntegrityException or NullReferenceException or OverflowException or IOException)
        {
            throw No(ex is NullReferenceException or KeyNotFoundException ? "parts are missing" : ex.Message.TrimEnd('.'));
        }
    }
}
