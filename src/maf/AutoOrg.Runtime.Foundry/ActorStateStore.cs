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

/// <summary>
/// Pluggable durable actor state + two-phase post-commit outbox store for standalone MAF hosts.
/// Persists committed actor fields, envelope deduplication IDs, stashed envelopes, and pending outbox items
/// before side effects flush so a process crash between Phase 2A and Phase 2B can recover safely.
/// </summary>
public interface IActorStateStore
{
    Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default);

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

        foreach (var actorDir in Directory.GetDirectories(_rootDir))
        {
            var actorName = Path.GetFileName(actorDir);
            if (!actors.TryGetValue(actorName, out var decl)) continue;

            foreach (var file in Directory.GetFiles(actorDir, "*.actor.json"))
            {
                ct.ThrowIfCancellationRequested();
                var json = File.ReadAllText(file);
                var dto = JsonSerializer.Deserialize<PersistedActorFileDto>(json);
                if (dto is null) continue;
                var state = DeserializeState(dto, decl);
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

public static class ActorStateStoreFactory
{
    public static IActorStateStore Create(ActorStoreBindingEntry? binding, string? baseDirectory)
    {
        if (binding is null || string.Equals(binding.Backend, "in_memory", StringComparison.OrdinalIgnoreCase))
            return new InMemoryActorStateStore();

        if (string.Equals(binding.Backend, "json_dir", StringComparison.OrdinalIgnoreCase))
        {
            var rel = string.IsNullOrWhiteSpace(binding.Path) ? "data/actors" : binding.Path;
            var root = baseDirectory ?? Directory.GetCurrentDirectory();
            var full = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
            return new JsonDirActorStateStore(full);
        }

        throw new NotSupportedException(
            $"Actor store backend '{binding.Backend}' is not built into AutoOrg.Runtime.Foundry. " +
            "Use 'in_memory' or 'json_dir', pass a custom IActorStateStore into OrgFabricEngine, or host durable actors on AutoOrg.Runtime.Orleans.");
    }
}
