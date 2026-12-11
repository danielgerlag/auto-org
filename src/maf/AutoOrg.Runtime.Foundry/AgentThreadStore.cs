using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

/// <summary>
/// Pluggable persistence backend for Microsoft Agent Framework `AgentSession` conversation threads
/// on agents declaring `thread_by(&lt;field&gt;)`.
/// </summary>
public interface IAgentThreadStore
{
    string BackendDescription { get; }
    Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default);
    Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default);
    IReadOnlyList<string> ListThreadKeys(string agentName);
    Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default);
}

public sealed class InMemoryAgentThreadStore : IAgentThreadStore
{
    private readonly ConcurrentDictionary<string, JsonElement> _sessions = new(StringComparer.Ordinal);
    public string BackendDescription => "in_memory";

    public Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
        => Task.FromResult(_sessions.TryGetValue($"{agentName}::{threadKey}", out var el) ? (JsonElement?)el.Clone() : null);

    public Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        _sessions[$"{agentName}::{threadKey}"] = serializedSession.Clone();
        return Task.CompletedTask;
    }

    public IReadOnlyList<string> ListThreadKeys(string agentName)
    {
        var prefix = $"{agentName}::";
        return _sessions.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => k[prefix.Length..])
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
    }

    public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        _sessions.TryRemove($"{agentName}::{threadKey}", out _);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Concrete disk-persisted MAF `AgentSession` thread store (`[threads] backend = "json_dir"`).
/// Stores one JSON file per `(agentName, threadKey)` so conversation threads resume cleanly across restarts.
/// </summary>
public sealed class JsonDirAgentThreadStore : IAgentThreadStore
{
    private readonly string _rootDir;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.Ordinal);
    public string BackendDescription => $"json_dir ({_rootDir})";

    private sealed record PersistedThread(string ThreadKey, JsonElement Session);

    public JsonDirAgentThreadStore(string rootDir)
    {
        _rootDir = rootDir;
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
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Session", out var wrapped))
                return wrapped.Clone();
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
            var formatted = JsonSerializer.Serialize(new PersistedThread(threadKey, serializedSession), new JsonSerializerOptions { WriteIndented = true });
            AtomicFileIO.WriteAllTextAtomic(path, formatted);
        }
        finally { sem.Release(); }
    }

    public IReadOnlyList<string> ListThreadKeys(string agentName)
    {
        var agentDir = Path.Combine(_rootDir, Sanitize(agentName));
        if (!Directory.Exists(agentDir)) return [];
        var keys = new List<string>();
        foreach (var file in Directory.GetFiles(agentDir, "*.session.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("ThreadKey", out var tk) && tk.GetString() is { Length: > 0 } k)
                {
                    keys.Add(k);
                    continue;
                }
            }
            catch { }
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
            if (File.Exists(path)) File.Delete(path);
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
    public static IAgentThreadStore Create(ThreadStoreBindingEntry? binding, string? baseDirectory)
    {
        if (binding is null || binding.Backend == "in_memory")
            return new InMemoryAgentThreadStore();

        if (binding.Backend == "json_dir")
        {
            var root = baseDirectory ?? Directory.GetCurrentDirectory();
            var rel = string.IsNullOrWhiteSpace(binding.Path) ? "data/threads" : binding.Path;
            var full = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
            return new JsonDirAgentThreadStore(full);
        }

        throw new InvalidOperationException($"Unsupported thread store backend '{binding.Backend}'.");
    }
}
