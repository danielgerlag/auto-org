using System.Collections.Concurrent;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

public sealed record ActorPersistedEntry(
    string ActorName,
    string Key,
    ActorInstanceState State,
    IReadOnlyList<OutboxEffect> PendingOutbox,
    string CorrelationId);

public sealed class NoopAsyncDisposable : IAsyncDisposable
{
    public static readonly NoopAsyncDisposable Instance = new();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Pluggable durable actor state + two-phase post-commit outbox store for standalone MAF hosts.
/// Persists committed actor fields, envelope deduplication IDs, stashed envelopes, and pending outbox items
/// before side effects flush so a process crash between Phase 2A and Phase 2B can recover safely.
/// Distributed stores (such as PostgreSQL) also opt into `IsDistributed`, `LoadOneAsync`, and `AcquireDistributedLockAsync`
/// so multiple pods behind a load balancer share authoritative actor state without stale caches or races.
/// </summary>
public interface IActorStateStore
{
    bool IsDistributed => false;

    Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default);

    Task<ActorPersistedEntry?> LoadOneAsync(
        string actorName,
        string key,
        ActorDecl actor,
        CancellationToken ct = default)
        => Task.FromResult<ActorPersistedEntry?>(null);

    Task<IAsyncDisposable> AcquireDistributedLockAsync(
        string actorName,
        string key,
        CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);

    Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        TimeSpan minAge,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ActorPersistedEntry>>([]);

    Task SaveAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        IReadOnlyList<OutboxEffect> pendingOutbox,
        string correlationId,
        CancellationToken ct = default);

    Task ClearPendingOutboxAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        string correlationId,
        CancellationToken ct = default);
}

public sealed class InMemoryActorStateStore : IActorStateStore
{
    private readonly ConcurrentDictionary<(string Actor, string Key), ActorPersistedEntry> _store = new();

    public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ActorPersistedEntry>>(
            _store.Values.Select(e => e with { State = e.State.Clone() }).ToList());

    public Task SaveAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        IReadOnlyList<OutboxEffect> pendingOutbox,
        string correlationId,
        CancellationToken ct = default)
    {
        _store[(actorName, key)] = new ActorPersistedEntry(
            actorName, key, state.Clone(), pendingOutbox.ToList(), correlationId);
        return Task.CompletedTask;
    }

    public Task ClearPendingOutboxAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        string correlationId,
        CancellationToken ct = default)
    {
        _store[(actorName, key)] = new ActorPersistedEntry(actorName, key, state.Clone(), [], correlationId);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Zero-dependency crash-safe JSON directory store for standalone MAF deployments (`[actors] backend = "json_dir"`).
/// Writes atomically via temp file + rename per `<actor>/<key>.actor.json`.
/// </summary>
public sealed class JsonDirActorStateStore : IActorStateStore
{
    private readonly string _rootDir;
    private readonly ConcurrentDictionary<string, object> _fileLocks = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public JsonDirActorStateStore(string rootDir)
    {
        _rootDir = Path.GetFullPath(rootDir);
        Directory.CreateDirectory(_rootDir);
    }

    public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default)
    {
        var results = new List<ActorPersistedEntry>();
        if (!Directory.Exists(_rootDir)) return Task.FromResult<IReadOnlyList<ActorPersistedEntry>>(results);

        var bySanitized = new Dictionary<string, (string ActorName, ActorDecl Decl)>(StringComparer.Ordinal);
        foreach (var (name, decl) in actors)
            bySanitized[Sanitize(name)] = (name, decl);

        foreach (var actorDir in Directory.GetDirectories(_rootDir))
        {
            var dirName = Path.GetFileName(actorDir);
            if (!actors.TryGetValue(dirName, out var decl) &&
                (!bySanitized.TryGetValue(dirName, out var mapped) || (decl = mapped.Decl) is null))
                continue;

            foreach (var file in Directory.GetFiles(actorDir, "*.actor.json"))
            {
                ct.ThrowIfCancellationRequested();
                var json = File.ReadAllText(file);
                var dto = JsonSerializer.Deserialize<PersistedActorFileDto>(json);
                if (dto is null) continue;
                var effectiveDecl = actors.TryGetValue(dto.ActorName, out var exactDecl) ? exactDecl : decl;
                var state = DeserializeState(dto, effectiveDecl);
                var outbox = dto.PendingOutbox.Select(DeserializeOutbox).Where(o => o is not null).Cast<OutboxEffect>().ToList();
                results.Add(new ActorPersistedEntry(dto.ActorName, dto.Key, state, outbox, dto.CorrelationId));
            }
        }
        return Task.FromResult<IReadOnlyList<ActorPersistedEntry>>(results);
    }

    public Task SaveAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        IReadOnlyList<OutboxEffect> pendingOutbox,
        string correlationId,
        CancellationToken ct = default)
    {
        var target = FilePath(actorName, key);
        var dto = Serialize(actorName, key, state, pendingOutbox, correlationId);
        var json = JsonSerializer.Serialize(dto, JsonOpts);
        var gate = _fileLocks.GetOrAdd(target, _ => new object());
        lock (gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, target, overwrite: true);
        }
        return Task.CompletedTask;
    }

    public Task ClearPendingOutboxAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        string correlationId,
        CancellationToken ct = default)
        => SaveAsync(actorName, key, state, [], correlationId, ct);

    private string FilePath(string actorName, string key)
    {
        var safeActor = Sanitize(actorName);
        var safeKey = Sanitize(key);
        return Path.Combine(_rootDir, safeActor, $"{safeKey}.actor.json");
    }

    private static string Sanitize(string s)
        => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    private static PersistedActorFileDto Serialize(
        string actorName,
        string key,
        ActorInstanceState state,
        IReadOnlyList<OutboxEffect> pendingOutbox,
        string correlationId)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in state.Fields)
        {
            object? boxed = v is HashSet<string> hs ? hs.OrderBy(x => x, StringComparer.Ordinal).ToArray() : v;
            fields[k] = JsonSerializer.SerializeToElement(boxed);
        }

        var stashed = state.StashedEnvelopes.Select(e => new PersistedEnvelopeDto(
            e.EnvelopeId,
            e.CorrelationId,
            e.Sender,
            e.Target,
            e.MsgType,
            e.Payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal)
        )).ToList();

        var outbox = pendingOutbox.Select(SerializeOutbox).ToList();

        return new PersistedActorFileDto(
            actorName,
            key,
            correlationId,
            fields,
            state.ProcessedEnvelopeIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            stashed,
            outbox);
    }

    private static PersistedOutboxDto SerializeOutbox(OutboxEffect eff) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => new PersistedOutboxDto(
            "irreversible_tool", irr.IdempotencyKey, irr.ToolName, irr.OpName,
            irr.NamedArgs.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal)),
        EmitMessageOutbox em => new PersistedOutboxDto(
            "emit_message", null, em.Target, em.MsgType,
            em.Payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal)),
        RequestApprovalOutbox ra => new PersistedOutboxDto(
            "request_approval", null, ra.RoleName, ra.BoundHash, null),
        EscalateOutbox esc => new PersistedOutboxDto(
            "escalate", null, esc.RoleName, esc.Reason, null),
        AppendMemoryOutbox am => new PersistedOutboxDto(
            "append_memory", null, am.MemoryName, am.Entry, null),
        CurateMemoryOutbox cm => new PersistedOutboxDto(
            "curate_memory", null, cm.MemoryName, cm.Entry, null),
        ScheduleTimerOutbox st => new PersistedOutboxDto(
            "schedule_timer", st.EveryDuration, st.TimerName, st.AfterDuration, null),
        CancelTimerOutbox ctOut => new PersistedOutboxDto(
            "cancel_timer", null, ctOut.TimerName, "", null),
        ScheduleReminderOutbox sr => new PersistedOutboxDto(
            "schedule_reminder", sr.EveryDuration, sr.ReminderName, sr.AfterDuration, null),
        CancelReminderOutbox crOut => new PersistedOutboxDto(
            "cancel_reminder", null, crOut.ReminderName, "", null),
        _ => throw new NotSupportedException($"Unsupported OutboxEffect '{eff.GetType().Name}'")
    };

    private static OutboxEffect? DeserializeOutbox(PersistedOutboxDto dto) => dto.Kind switch
    {
        "irreversible_tool" => new InvokeIrreversibleToolOutbox(
            dto.IdempotencyKey ?? "",
            dto.TargetOrTool,
            dto.OpOrDetail,
            UnwrapMap(dto.Args)),
        "emit_message" => new EmitMessageOutbox(
            dto.TargetOrTool,
            dto.OpOrDetail,
            UnwrapMap(dto.Args)),
        "request_approval" => new RequestApprovalOutbox(dto.TargetOrTool, dto.OpOrDetail),
        "escalate" => new EscalateOutbox(dto.TargetOrTool, dto.OpOrDetail),
        "append_memory" => new AppendMemoryOutbox(dto.TargetOrTool, dto.OpOrDetail),
        "curate_memory" => new CurateMemoryOutbox(dto.TargetOrTool, dto.OpOrDetail),
        "schedule_timer" => new ScheduleTimerOutbox(dto.TargetOrTool, dto.OpOrDetail, string.IsNullOrWhiteSpace(dto.IdempotencyKey) ? null : dto.IdempotencyKey),
        "cancel_timer" => new CancelTimerOutbox(dto.TargetOrTool),
        "schedule_reminder" => new ScheduleReminderOutbox(dto.TargetOrTool, dto.OpOrDetail, string.IsNullOrWhiteSpace(dto.IdempotencyKey) ? null : dto.IdempotencyKey),
        "cancel_reminder" => new CancelReminderOutbox(dto.TargetOrTool),
        _ => null
    };

    private static ActorInstanceState DeserializeState(PersistedActorFileDto dto, ActorDecl decl)
    {
        var initial = ActorInstanceState.CreateInitial(decl);
        var fields = new Dictionary<string, object?>(initial.Fields, StringComparer.Ordinal);

        foreach (var (k, el) in dto.Fields)
        {
            if (initial.Fields.TryGetValue(k, out var initVal) && initVal is HashSet<string>)
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                if (el.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in el.EnumerateArray())
                        if (item.GetString() is { } s) set.Add(s);
                }
                fields[k] = set;
            }
            else
            {
                fields[k] = UnwrapJsonElement(el);
            }
        }

        var stashed = dto.StashedEnvelopes.Select(e => new OrgEnvelope(
            e.EnvelopeId,
            e.CorrelationId,
            e.Sender,
            e.Target,
            e.MsgType,
            UnwrapMap(e.Payload))).ToList();

        return new ActorInstanceState(
            fields,
            new HashSet<string>(dto.ProcessedEnvelopeIds, StringComparer.Ordinal),
            stashed);
    }

    private static Dictionary<string, object?> UnwrapMap(Dictionary<string, JsonElement>? map)
    {
        var res = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (map is null) return res;
        foreach (var (k, v) in map) res[k] = UnwrapJsonElement(v);
        return res;
    }

    private static object? UnwrapJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt32(out var i) ? i : el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array => el.EnumerateArray().Select(UnwrapJsonElement).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => UnwrapJsonElement(p.Value), StringComparer.Ordinal),
        _ => el.GetRawText()
    };

    private sealed record PersistedEnvelopeDto(
        string EnvelopeId,
        string CorrelationId,
        string Sender,
        string Target,
        string MsgType,
        Dictionary<string, JsonElement> Payload);

    private sealed record PersistedOutboxDto(
        string Kind,
        string? IdempotencyKey,
        string TargetOrTool,
        string OpOrDetail,
        Dictionary<string, JsonElement>? Args);

    private sealed record PersistedActorFileDto(
        string ActorName,
        string Key,
        string CorrelationId,
        Dictionary<string, JsonElement> Fields,
        List<string> ProcessedEnvelopeIds,
        List<PersistedEnvelopeDto> StashedEnvelopes,
        List<PersistedOutboxDto> PendingOutbox);
}

public static class ActorStateCodec
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    public static string SerializeEntry(
        string actorName,
        string key,
        ActorInstanceState state,
        IReadOnlyList<OutboxEffect> pendingOutbox,
        string correlationId)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in state.Fields)
        {
            object? boxed = v is HashSet<string> hs ? hs.OrderBy(x => x, StringComparer.Ordinal).ToArray() : v;
            fields[k] = JsonSerializer.SerializeToElement(boxed);
        }

        var stashed = state.StashedEnvelopes.Select(e => new
        {
            e.EnvelopeId,
            e.CorrelationId,
            e.Sender,
            e.Target,
            e.MsgType,
            Payload = e.Payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal)
        }).ToList();

        var outbox = pendingOutbox.Select(SerializeOutbox).ToList();

        return JsonSerializer.Serialize(new
        {
            ActorName = actorName,
            Key = key,
            CorrelationId = correlationId,
            Fields = fields,
            ProcessedEnvelopeIds = state.ProcessedEnvelopeIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            StashedEnvelopes = stashed,
            PendingOutbox = outbox
        }, JsonOpts);
    }

    public static ActorPersistedEntry? DeserializeEntry(string json, IReadOnlyDictionary<string, ActorDecl> actors)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("ActorName", out var anEl) && !root.TryGetProperty("actor_name", out anEl))
            return null;
        var actorName = anEl.GetString() ?? "";
        if (!actors.TryGetValue(actorName, out var decl)) return null;
        var key = (root.TryGetProperty("Key", out var kEl) ? kEl : root.GetProperty("key")).GetString() ?? "";
        var corrId = root.TryGetProperty("CorrelationId", out var cEl)
            ? cEl.GetString() ?? key
            : (root.TryGetProperty("correlation_id", out var c2El) ? c2El.GetString() ?? key : key);

        var initial = ActorInstanceState.CreateInitial(decl);
        var fields = new Dictionary<string, object?>(initial.Fields, StringComparer.Ordinal);
        JsonElement stateContainer = root.TryGetProperty("state", out var pyState) && pyState.ValueKind == JsonValueKind.Object ? pyState : root;
        if ((stateContainer.TryGetProperty("Fields", out var fieldsEl) || stateContainer.TryGetProperty("fields", out fieldsEl))
            && fieldsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in fieldsEl.EnumerateObject())
            {
                if (initial.Fields.TryGetValue(prop.Name, out var initVal) && initVal is HashSet<string>)
                {
                    var set = new HashSet<string>(StringComparer.Ordinal);
                    JsonElement arr = prop.Value.ValueKind == JsonValueKind.Object && prop.Value.TryGetProperty("__set__", out var pySet)
                        ? pySet
                        : prop.Value;
                    if (arr.ValueKind == JsonValueKind.Array)
                        foreach (var item in arr.EnumerateArray())
                            if (item.GetString() is { } s) set.Add(s);
                    fields[prop.Name] = set;
                }
                else
                {
                    fields[prop.Name] = Unwrap(prop.Value);
                }
            }
        }

        var processed = new HashSet<string>(StringComparer.Ordinal);
        if ((stateContainer.TryGetProperty("ProcessedEnvelopeIds", out var procEl) || stateContainer.TryGetProperty("processed_ids", out procEl))
            && procEl.ValueKind == JsonValueKind.Array)
            foreach (var item in procEl.EnumerateArray())
                if (item.GetString() is { } id) processed.Add(id);

        var stashed = new List<OrgEnvelope>();
        if ((stateContainer.TryGetProperty("StashedEnvelopes", out var stEl) || stateContainer.TryGetProperty("stashed", out stEl))
            && stEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in stEl.EnumerateArray())
            {
                stashed.Add(new OrgEnvelope(
                    GetStringEither(e, "EnvelopeId", "envelope_id"),
                    GetStringEither(e, "CorrelationId", "correlation_id"),
                    GetStringEither(e, "Sender", "sender"),
                    GetStringEither(e, "Target", "target"),
                    GetStringEither(e, "MsgType", "msg_type"),
                    e.TryGetProperty("Payload", out var pEl) ? UnwrapObject(pEl)
                        : (e.TryGetProperty("payload", out var p2El) ? UnwrapObject(p2El) : new Dictionary<string, object?>(StringComparer.Ordinal))));
            }
        }

        var outbox = new List<OutboxEffect>();
        if ((root.TryGetProperty("PendingOutbox", out var obEl) || root.TryGetProperty("pending_outbox", out obEl))
            && obEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in obEl.EnumerateArray())
            {
                var eff = DeserializeOutbox(item);
                if (eff is not null) outbox.Add(eff);
            }
        }

        return new ActorPersistedEntry(actorName, key, new ActorInstanceState(fields, processed, stashed), outbox, corrId);
    }

    private static string GetStringEither(JsonElement el, string pascal, string snake)
        => el.TryGetProperty(pascal, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? ""
            : (el.TryGetProperty(snake, out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "");

    private static object SerializeOutbox(OutboxEffect eff) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => new
        {
            Kind = "irreversible_tool",
            IdempotencyKey = (string?)irr.IdempotencyKey,
            TargetOrTool = irr.ToolName,
            OpOrDetail = irr.OpName,
            Args = (Dictionary<string, JsonElement>?)irr.NamedArgs.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal)
        },
        EmitMessageOutbox em => new
        {
            Kind = "emit_message",
            IdempotencyKey = (string?)null,
            TargetOrTool = em.Target,
            OpOrDetail = em.MsgType,
            Args = (Dictionary<string, JsonElement>?)em.Payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value), StringComparer.Ordinal)
        },
        RequestApprovalOutbox ra => new
        {
            Kind = "request_approval",
            IdempotencyKey = (string?)null,
            TargetOrTool = ra.RoleName,
            OpOrDetail = ra.BoundHash,
            Args = (Dictionary<string, JsonElement>?)null
        },
        EscalateOutbox esc => new
        {
            Kind = "escalate",
            IdempotencyKey = (string?)null,
            TargetOrTool = esc.RoleName,
            OpOrDetail = esc.Reason,
            Args = (Dictionary<string, JsonElement>?)null
        },
        AppendMemoryOutbox am => new
        {
            Kind = "append_memory",
            IdempotencyKey = (string?)null,
            TargetOrTool = am.MemoryName,
            OpOrDetail = am.Entry,
            Args = (Dictionary<string, JsonElement>?)null
        },
        CurateMemoryOutbox cm => new
        {
            Kind = "curate_memory",
            IdempotencyKey = (string?)null,
            TargetOrTool = cm.MemoryName,
            OpOrDetail = cm.Entry,
            Args = (Dictionary<string, JsonElement>?)null
        },
        ScheduleTimerOutbox st => new
        {
            Kind = "schedule_timer",
            IdempotencyKey = st.EveryDuration,
            TargetOrTool = st.TimerName,
            OpOrDetail = st.AfterDuration,
            Args = (Dictionary<string, JsonElement>?)null
        },
        CancelTimerOutbox ctOut => new
        {
            Kind = "cancel_timer",
            IdempotencyKey = (string?)null,
            TargetOrTool = ctOut.TimerName,
            OpOrDetail = "",
            Args = (Dictionary<string, JsonElement>?)null
        },
        ScheduleReminderOutbox sr => new
        {
            Kind = "schedule_reminder",
            IdempotencyKey = sr.EveryDuration,
            TargetOrTool = sr.ReminderName,
            OpOrDetail = sr.AfterDuration,
            Args = (Dictionary<string, JsonElement>?)null
        },
        CancelReminderOutbox crOut => new
        {
            Kind = "cancel_reminder",
            IdempotencyKey = (string?)null,
            TargetOrTool = crOut.ReminderName,
            OpOrDetail = "",
            Args = (Dictionary<string, JsonElement>?)null
        },
        _ => throw new NotSupportedException($"Unsupported OutboxEffect '{eff.GetType().Name}'")
    };

    private static OutboxEffect? DeserializeOutbox(JsonElement el)
    {
        var kind = GetStringEither(el, "Kind", "kind");
        if (el.TryGetProperty("TargetOrTool", out _))
        {
            var tgt = el.GetProperty("TargetOrTool").GetString() ?? "";
            var op = el.GetProperty("OpOrDetail").GetString() ?? "";
            var idem = el.TryGetProperty("IdempotencyKey", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
            var args = el.TryGetProperty("Args", out var aEl) && aEl.ValueKind == JsonValueKind.Object ? UnwrapObject(aEl) : new Dictionary<string, object?>(StringComparer.Ordinal);
            return kind switch
            {
                "irreversible_tool" => new InvokeIrreversibleToolOutbox(idem, tgt, op, args),
                "emit_message" or "emit" => new EmitMessageOutbox(tgt, op, args),
                "request_approval" => new RequestApprovalOutbox(tgt, op),
                "escalate" => new EscalateOutbox(tgt, op),
                "append_memory" => new AppendMemoryOutbox(tgt, op),
                "curate_memory" => new CurateMemoryOutbox(tgt, op),
                "schedule_timer" => new ScheduleTimerOutbox(tgt, op, string.IsNullOrWhiteSpace(idem) ? null : idem),
                "cancel_timer" => new CancelTimerOutbox(tgt),
                "schedule_reminder" => new ScheduleReminderOutbox(tgt, op, string.IsNullOrWhiteSpace(idem) ? null : idem),
                "cancel_reminder" => new CancelReminderOutbox(tgt),
                _ => null
            };
        }

        // Python snake_case outbox format
        return kind switch
        {
            "irreversible_tool" => new InvokeIrreversibleToolOutbox(
                GetStringEither(el, "IdempotencyKey", "idempotency_key"),
                GetStringEither(el, "Tool", "tool"),
                GetStringEither(el, "Op", "op"),
                el.TryGetProperty("args", out var aEl) && aEl.ValueKind == JsonValueKind.Object ? UnwrapObject(aEl) : new Dictionary<string, object?>(StringComparer.Ordinal)),
            "emit" or "emit_message" => new EmitMessageOutbox(
                GetStringEither(el, "Target", "target"),
                GetStringEither(el, "MsgType", "msg_type"),
                el.TryGetProperty("payload", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? UnwrapObject(pEl) : new Dictionary<string, object?>(StringComparer.Ordinal)),
            "request_approval" => new RequestApprovalOutbox(
                GetStringEither(el, "Role", "role"),
                GetStringEither(el, "BoundHash", "bound_hash")),
            "escalate" => new EscalateOutbox(
                GetStringEither(el, "Role", "role"),
                GetStringEither(el, "Reason", "reason")),
            "append_memory" => new AppendMemoryOutbox(
                GetStringEither(el, "Memory", "memory"),
                GetStringEither(el, "Entry", "entry")),
            "curate_memory" => new CurateMemoryOutbox(
                GetStringEither(el, "Memory", "memory"),
                GetStringEither(el, "Entry", "entry")),
            "schedule_timer" => new ScheduleTimerOutbox(
                GetStringEither(el, "TimerName", "timer_name"),
                GetStringEither(el, "AfterDuration", "after_duration"),
                GetStringEither(el, "EveryDuration", "every_duration") is { Length: > 0 } evT ? evT : null),
            "cancel_timer" => new CancelTimerOutbox(
                GetStringEither(el, "TimerName", "timer_name")),
            "schedule_reminder" => new ScheduleReminderOutbox(
                GetStringEither(el, "ReminderName", "reminder_name"),
                GetStringEither(el, "AfterDuration", "after_duration"),
                GetStringEither(el, "EveryDuration", "every_duration") is { Length: > 0 } evR ? evR : null),
            "cancel_reminder" => new CancelReminderOutbox(
                GetStringEither(el, "ReminderName", "reminder_name")),
            _ => null
        };
    }

    private static Dictionary<string, object?> UnwrapObject(JsonElement obj)
    {
        var res = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject()) res[p.Name] = Unwrap(p.Value);
        return res;
    }

    private static object? Unwrap(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt32(out var i) ? i : el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array => el.EnumerateArray().Select(Unwrap).ToList(),
        JsonValueKind.Object => UnwrapObject(el),
        _ => el.GetRawText()
    };
}

public static class ActorStateStoreFactory
{
    private static readonly ConcurrentDictionary<string, Func<ActorStoreBindingEntry, string?, IActorStateStore>> _registry =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string backendName, Func<ActorStoreBindingEntry, string?, IActorStateStore> factory)
        => _registry[backendName] = factory;

    public static IActorStateStore Create(ActorStoreBindingEntry? binding, string? baseDirectory)
    {
        if (binding is null || string.Equals(binding.Backend, "in_memory", StringComparison.OrdinalIgnoreCase))
            return new InMemoryActorStateStore();

        if (_registry.TryGetValue(binding.Backend, out var customFactory))
            return customFactory(binding, baseDirectory);

        if (string.Equals(binding.Backend, "json_dir", StringComparison.OrdinalIgnoreCase))
        {
            var rel = string.IsNullOrWhiteSpace(binding.Path) ? "data/actors" : binding.Path;
            var root = baseDirectory ?? Directory.GetCurrentDirectory();
            var full = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
            return new JsonDirActorStateStore(full);
        }

        throw new NotSupportedException(
            $"Actor store backend '{binding.Backend}' is not registered. " +
            "Register a companion persistence package (e.g. AutoOrg.Persistence.Postgres, AutoOrg.Persistence.AzureStorage, or AutoOrg.Persistence.Cosmos), use 'in_memory'/'json_dir', or host on AutoOrg.Runtime.Orleans.");
    }
}
