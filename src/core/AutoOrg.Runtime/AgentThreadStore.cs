using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public static class AgentThreadJson
{
    public static JsonElement ParseNormalized(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return NeedsMetadataReordering(doc.RootElement)
            ? RewriteNormalized(doc.RootElement)
            : doc.RootElement.Clone();
    }

    public static JsonElement NormalizeMetadataPropertyOrder(JsonElement element)
        => NeedsMetadataReordering(element) ? RewriteNormalized(element) : element;

    private static int MetadataRank(string name) => name switch
    {
        "$id" => 0,
        "$ref" => 1,
        "$type" => 2,
        "$values" => 3,
        _ => -1,
    };

    private static bool NeedsMetadataReordering(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                bool seenRegular = false;
                int lastRank = -1;
                foreach (var prop in element.EnumerateObject())
                {
                    int rank = MetadataRank(prop.Name);
                    if (rank >= 0)
                    {
                        if (seenRegular || rank < lastRank) return true;
                        lastRank = rank;
                    }
                    else
                    {
                        seenRegular = true;
                    }
                    if (NeedsMetadataReordering(prop.Value)) return true;
                }
                return false;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (NeedsMetadataReordering(item)) return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static JsonElement RewriteNormalized(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteNormalized(writer, element);
        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static void WriteNormalized(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                WriteMetadataIfPresent(writer, element, "$id");
                WriteMetadataIfPresent(writer, element, "$ref");
                WriteMetadataIfPresent(writer, element, "$type");
                WriteMetadataIfPresent(writer, element, "$values");
                foreach (var prop in element.EnumerateObject())
                {
                    if (MetadataRank(prop.Name) >= 0) continue;
                    writer.WritePropertyName(prop.Name);
                    WriteNormalized(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteNormalized(writer, item);
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteMetadataIfPresent(Utf8JsonWriter writer, JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return;
        writer.WritePropertyName(name);
        WriteNormalized(writer, value);
    }
}

public interface IThreadTurn : IAsyncDisposable
{
    Task<JsonElement?> LoadAsync(string name, CancellationToken ct);
    Task SaveAsync(string name, JsonElement session, CancellationToken ct);
    async Task SaveWithProcessedAsync(string agent, JsonElement session, JsonElement processed, CancellationToken ct)
    {
        await SaveAsync(agent, session, ct).ConfigureAwait(false);
        await SaveAsync($"__agent_processed__:{agent}", processed, ct).ConfigureAwait(false);
    }
}

internal sealed class ThreadTurn(IAgentThreadStore store, string key, IAsyncDisposable handle) : IThreadTurn
{
    public Task<JsonElement?> LoadAsync(string name, CancellationToken ct) => store.LoadAsync(name, key, ct);
    public Task SaveAsync(string name, JsonElement session, CancellationToken ct) => store.SaveAsync(name, key, session, ct);
    public ValueTask DisposeAsync() => handle.DisposeAsync();
}

/// <summary>
/// Pluggable persistence backend for Microsoft Agent Framework `AgentSession` conversation threads
/// on agents declaring `agent Name[field]`.
/// </summary>
public interface IAgentThreadStore
{
    string BackendDescription { get; }
    string Capabilities => "framework-specific session JSON; no distributed turn coordination";
    Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default);
    Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default);
    IReadOnlyList<string> ListThreadKeys(string agentName);
    Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default);
    /// <summary>
    /// Holds a conversation or a sandbox workspace. Not reentrant. A store without a lock of its own only excludes other users of
    /// the same store object.
    /// </summary>
    Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default)
        => ProcessLocks.Of(this).AcquireAsync(agentName, threadKey, ct);
    async Task<IThreadTurn> OpenTurnAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var handle = await AcquireDistributedLockAsync(agentName, threadKey, ct).ConfigureAwait(false);
        return handle as IThreadTurn ?? new ThreadTurn(this, threadKey, handle);
    }
}

/// <summary>The locks of a store that has none of its own. Each exists only while someone holds it or waits for it.</summary>
internal sealed class ProcessLocks
{
    private static readonly ConditionalWeakTable<IAgentThreadStore, ProcessLocks> Stores = new();
    private readonly Dictionary<(string Name, string Key), Entry> _entries = [];

    public static ProcessLocks Of(IAgentThreadStore store) => Stores.GetValue(store, _ => new ProcessLocks());

    public async Task<IAsyncDisposable> AcquireAsync(string name, string key, CancellationToken ct)
    {
        Entry? entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue((name, key), out entry)) _entries[(name, key)] = entry = new Entry();
            entry.Users++;
        }
        try { await entry.Gate.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            Leave(name, key, entry);
            throw;
        }
        return new Handle(() =>
        {
            entry.Gate.Release();
            Leave(name, key, entry);
        });
    }

    private void Leave(string name, string key, Entry entry)
    {
        lock (_entries)
            if (--entry.Users == 0) _entries.Remove((name, key));
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users;
    }

    private sealed class Handle(Action release) : IAsyncDisposable
    {
        private Action? _release = release;
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class InMemoryAgentThreadStore : IAgentThreadStore
{
    private readonly TimeSpan? _ttl;
    private readonly ConcurrentDictionary<string, (JsonElement Session, DateTimeOffset SavedAt)> _sessions = new(StringComparer.Ordinal);
    public string BackendDescription => _ttl is { } t ? $"in_memory (ttl={t.TotalHours:0.##}h)" : "in_memory";
    public string Capabilities => "volatile detached session JSON; process-local only; application TTL";

    public InMemoryAgentThreadStore(TimeSpan? ttl = null) => _ttl = ttl;

    public Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var k = $"{agentName}::{threadKey}";
        if (!_sessions.TryGetValue(k, out var entry)) return Task.FromResult<JsonElement?>(null);
        if (_ttl is { } ttl && DateTimeOffset.UtcNow - entry.SavedAt > ttl)
        {
            _sessions.TryRemove(k, out _);
            return Task.FromResult<JsonElement?>(null);
        }
        return Task.FromResult<JsonElement?>(entry.Session.Clone());
    }

    public Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        _sessions[$"{agentName}::{threadKey}"] = (serializedSession.Clone(), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public IReadOnlyList<string> ListThreadKeys(string agentName)
    {
        var prefix = $"{agentName}::";
        var now = DateTimeOffset.UtcNow;
        var keys = new List<string>();
        foreach (var (k, v) in _sessions)
        {
            if (!k.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (_ttl is { } ttl && now - v.SavedAt > ttl)
            {
                _sessions.TryRemove(k, out _);
                continue;
            }
            keys.Add(k[prefix.Length..]);
        }
        return keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        _sessions.TryRemove($"{agentName}::{threadKey}", out _);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Concrete disk-persisted MAF `AgentSession` thread store (`[threads] backend = "json_dir"`).
/// Stores one JSON file per `(agentName, threadKey)` so conversation threads resume cleanly across restarts,
/// with optional `ttl_hours` expiration.
/// </summary>
public sealed class JsonDirAgentThreadStore : IAgentThreadStore
{
    private readonly string _rootDir;
    private readonly TimeSpan? _ttl;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.Ordinal);
    public string BackendDescription => _ttl is { } t ? $"json_dir ({_rootDir}, ttl={t.TotalHours:0.##}h)" : $"json_dir ({_rootDir})";
    public string Capabilities => "durable framework-specific session JSON; atomic file replacement; single-writer; application TTL";

    private sealed record PersistedThread(string ThreadKey, JsonElement Session, DateTimeOffset? SavedAtUtc = null);

    public JsonDirAgentThreadStore(string rootDir, TimeSpan? ttl = null)
    {
        _rootDir = rootDir;
        _ttl = ttl;
        Directory.CreateDirectory(_rootDir);
    }

    public async Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var path = ResolveFilePath(agentName, threadKey);
        var sem = _fileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;
            var json = await AtomicFileIO.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (_ttl is { } ttl)
                {
                    DateTimeOffset savedAt = doc.RootElement.TryGetProperty("SavedAtUtc", out var tsEl) && tsEl.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(tsEl.GetString(), out var parsedTs)
                        ? parsedTs
                        : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                    if (DateTimeOffset.UtcNow - savedAt > ttl)
                    {
                        await AtomicFileIO.DeleteAsync(path, ct).ConfigureAwait(false);
                        return null;
                    }
                }
                if (doc.RootElement.TryGetProperty("Session", out var wrapped))
                    return wrapped.Clone();
            }
            return doc.RootElement.Clone();
        }
        finally { sem.Release(); }
    }

    public async Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        var path = ResolveFilePath(agentName, threadKey);
        var sem = _fileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var formatted = JsonSerializer.Serialize(new PersistedThread(threadKey, serializedSession, DateTimeOffset.UtcNow), new JsonSerializerOptions { WriteIndented = true });
            await AtomicFileIO.WriteAllTextAsync(path, formatted, ct).ConfigureAwait(false);
        }
        finally { sem.Release(); }
    }

    public IReadOnlyList<string> ListThreadKeys(string agentName)
    {
        var agentDir = Path.Combine(_rootDir, Sanitize(agentName));
        if (!Directory.Exists(agentDir)) return [];
        var now = DateTimeOffset.UtcNow;
        var keys = new List<string>();
        foreach (var file in Directory.GetFiles(agentDir, "*.session.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(AtomicFileIO.ReadAllText(file));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (_ttl is { } ttl)
                    {
                        DateTimeOffset savedAt = doc.RootElement.TryGetProperty("SavedAtUtc", out var tsEl) && tsEl.ValueKind == JsonValueKind.String
                            && DateTimeOffset.TryParse(tsEl.GetString(), out var parsedTs)
                            ? parsedTs
                            : new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                        if (now - savedAt > ttl)
                            continue;
                    }
                    if (doc.RootElement.TryGetProperty("ThreadKey", out var tk) && tk.GetString() is { Length: > 0 } k)
                    {
                        keys.Add(k);
                        continue;
                    }
                }
            }
            catch { }
            if (_ttl is { } fttl && now - new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) > fttl)
                continue;
            keys.Add(Path.GetFileName(file)[..^".session.json".Length]);
        }
        return keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    public async Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var path = ResolveFilePath(agentName, threadKey);
        var sem = _fileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path)) await AtomicFileIO.DeleteAsync(path, ct).ConfigureAwait(false);
        }
        finally { sem.Release(); }
    }

    private string ResolveFilePath(string agentName, string threadKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(threadKey)))[..10].ToLowerInvariant();
        var prefix = Sanitize(threadKey);
        if (prefix.Length > 32) prefix = prefix[..32];
        return Path.Combine(_rootDir, Sanitize(agentName), $"{prefix}_{hash}.session.json");
    }

    private static string Sanitize(string s)
        => new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
}

public static class AgentThreadStoreFactory
{
    private static readonly ConcurrentDictionary<string, Func<ThreadStoreBindingEntry, string?, IAgentThreadStore>> _registry =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string backendName, Func<ThreadStoreBindingEntry, string?, IAgentThreadStore> factory)
        => _registry[backendName] = factory;

    public static IAgentThreadStore Create(ThreadStoreBindingEntry? binding, string? baseDirectory)
        => Create(binding, baseDirectory, null);

    public static IAgentThreadStore Create(ThreadStoreBindingEntry? binding, string? baseDirectory, RuntimeProviders? plugins)
    {
        var ttl = binding?.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
        if (binding is null || binding.Backend == "in_memory")
            return new InMemoryAgentThreadStore(ttl);

        if ((plugins?.Thread.GetValueOrDefault(binding.Backend) ?? _registry.GetValueOrDefault(binding.Backend)) is { } customFactory)
            return customFactory(binding, baseDirectory);

        if (binding.Backend == "json_dir")
        {
            var root = baseDirectory ?? Directory.GetCurrentDirectory();
            var rel = string.IsNullOrWhiteSpace(binding.Path) ? "data/threads" : binding.Path;
            var full = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
            return new JsonDirAgentThreadStore(full, ttl);
        }

        throw new InvalidOperationException($"Unsupported thread store backend '{binding.Backend}'. Register a companion persistence package (e.g. AutoOrg.Persistence.Postgres, AutoOrg.Persistence.AzureStorage, or AutoOrg.Persistence.Cosmos).");
    }
}
