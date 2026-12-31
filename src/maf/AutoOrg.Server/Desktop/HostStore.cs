using System.Collections.Concurrent;
using System.Text.Json;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

internal sealed record StoredDocument(string Name, string Json, string Version, string? Path = null)
{
    public T As<T>() where T : class
    {
        try { return JsonSerializer.Deserialize<T>(Json, DesktopFiles.Json) ?? throw new JsonException("It is empty."); }
        catch (JsonException ex) { throw new InvalidOperationException($"{Path ?? Name} is damaged and can't be read. Restore it from a backup{(Path is null ? "" : ", or move it away to start without it")}.", ex); }
    }
}

/// <summary>
/// Where a host keeps what isn't an organization's own state: proposals, the passkey, connections, spending and history.
/// Everything belongs to one person. Documents are replaced only by someone who saw the current version, so any number of
/// processes can share a store.
/// </summary>
internal interface IHostStore
{
    StoredDocument? Read(string name);
    /// <summary>Stores only when the current version is still <paramref name="expected"/> (null: when there is none).</summary>
    bool TryWrite(string name, string json, string? expected);
    void Delete(string name);
    IReadOnlyList<StoredDocument> List(string prefix);

    void Append(string log, string line);
    /// <summary>The newest entries, oldest first.</summary>
    IReadOnlyList<string> ReadLog(string log, int limit);

    /// <summary>Keeps a value that can be taken once, by whichever process is asked first. It can hold a secret, so it is never written readably.</summary>
    void Keep(string id, string value, TimeSpan lifetime);
    string? Take(string id);

    /// <summary>One holder at a time, in every process that shares the store.</summary>
    Task<IAsyncDisposable> LockAsync(string name, CancellationToken ct);
}

internal static class HostStoreJson
{
    public static T? Read<T>(this IHostStore store, string name) where T : class
        => store.Read(name)?.As<T>();

    /// <summary>For documents that don't stand in each other's way: one that can't be read counts as missing.</summary>
    public static T? TryRead<T>(this IHostStore store, string name) where T : class => Try<T>(store.Read(name));

    public static IEnumerable<T> List<T>(this IHostStore store, string prefix) where T : class => store.List(prefix).Select(Try<T>).OfType<T>();

    private static T? Try<T>(StoredDocument? document) where T : class
    {
        try { return document?.As<T>(); }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"[aorg-server] {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Replaces a document with what <paramref name="change"/> makes of the current one, trying again when someone else was
    /// first. Returning null leaves it as it is.
    /// </summary>
    public static T? Update<T>(this IHostStore store, string name, Func<T?, T?> change) where T : class
    {
        while (true)
        {
            var current = store.Read(name);
            if (change(current?.As<T>()) is not { } next) return null;
            if (store.TryWrite(name, JsonSerializer.Serialize(next, DesktopFiles.Json), current?.Version)) return next;
        }
    }

    public static void Keep<T>(this IHostStore store, string id, T value, TimeSpan lifetime) => store.Keep(id, JsonSerializer.Serialize(value, DesktopFiles.Json), lifetime);

    public static T? Take<T>(this IHostStore store, string id) where T : class
        => store.Take(id) is { } json ? JsonSerializer.Deserialize<T>(json, DesktopFiles.Json) : null;
}

/// <summary>Private files in one directory, for the one process that owns it. Values that can be taken once stay in memory.</summary>
internal sealed class FileHostStore(string directory) : IHostStore
{
    private const int MaxKept = 256;

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Value, DateTimeOffset Until)> _kept = new(StringComparer.Ordinal);

    private string PathFor(string name) => Path.Combine(directory, name + ".json");

    public StoredDocument? Read(string name)
    {
        lock (_gate) return ReadFile(name, PathFor(name));
    }

    private static StoredDocument? ReadFile(string name, string path)
    {
        try
        {
            var json = AtomicFileIO.ReadAllText(path);
            return new(name, json, json, path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public bool TryWrite(string name, string json, string? expected)
    {
        var path = PathFor(name);
        lock (_gate)
        {
            if (ReadFile(name, path)?.Version != expected) return false;
            DesktopFiles.CreatePrivateDirectory(Path.GetDirectoryName(path)!);
            DesktopFiles.WritePrivate(path, json);
            return true;
        }
    }

    public void Delete(string name)
    {
        lock (_gate)
            if (File.Exists(PathFor(name))) AtomicFileIO.Delete(PathFor(name));
    }

    public IReadOnlyList<StoredDocument> List(string prefix)
    {
        var folder = Path.GetDirectoryName(PathFor(prefix + "x"))!;
        lock (_gate)
            return !Directory.Exists(folder) ? [] : Directory.EnumerateFiles(folder, "*.json")
                .Select(path => ReadFile(prefix[..(prefix.LastIndexOf('/') + 1)] + Path.GetFileNameWithoutExtension(path), path)).OfType<StoredDocument>()
                .Where(d => d.Name.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }

    private string LogPath(string log) => Path.Combine(directory, log + ".jsonl");

    public void Append(string log, string line)
    {
        lock (_gate) AtomicFileIO.AppendAllText(LogPath(log), line + "\n");
    }

    public IReadOnlyList<string> ReadLog(string log, int limit)
    {
        lock (_gate) return File.Exists(LogPath(log)) ? AtomicFileIO.ReadAllText(LogPath(log)).Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(limit).ToList() : [];
    }

    public void Keep(string id, string value, TimeSpan lifetime)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var stale in _kept.Where(k => k.Value.Until < now).Select(k => k.Key).ToList()) _kept.Remove(stale);
            if (_kept.Count >= MaxKept) _kept.Remove(_kept.MinBy(k => k.Value.Until).Key);
            _kept[id] = (value, now + lifetime);
        }
    }

    public string? Take(string id)
    {
        lock (_gate) return _kept.Remove(id, out var kept) && kept.Until >= DateTimeOffset.UtcNow ? kept.Value : null;
    }

    public async Task<IAsyncDisposable> LockAsync(string name, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
