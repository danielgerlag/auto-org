using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

public interface IMemoryStoreBackend
{
    string StoreName { get; }
    MemoryKind Kind { get; }
    string BackendDescription { get; }

    IReadOnlyList<string> ReadAll();
    IReadOnlyList<string> Query(string queryText, int topK = 5);
    void WriteOrAppend(string? key, string content, string author);
    void Propose(string content, string author);
    IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged();
    int CurateStaged(Func<string, bool>? filter = null);
    void ClearStaged();

    /// <summary>Atomically promote or discard a single staged proposal by 0-based index (canonical write first).</summary>
    int CurateStagedAtIndex(int index, bool promote)
    {
        var staged = PeekStaged();
        if (index < 0 || index >= staged.Count) return 0;
        var (author, entry) = staged[index];
        var remaining = staged.Where((_, i) => i != index).ToList();
        if (promote) WriteOrAppend(null, entry, author);
        ClearStaged();
        foreach (var (a, e) in remaining) Propose(e, a);
        return promote ? 1 : 0;
    }

    /// <summary>Atomically promote matching staged entry (or directly write if not staged; "*" promotes all).</summary>
    int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal))
            return CurateStaged();
        var staged = PeekStaged();
        var idx = -1;
        for (int i = 0; i < staged.Count; i++)
        {
            if (string.Equals(staged[i].Entry, entry, StringComparison.Ordinal)) { idx = i; break; }
        }
        if (idx >= 0) return CurateStagedAtIndex(idx, promote: true);
        WriteOrAppend(null, entry, curator);
        return 1;
    }
}

/// <summary>Default in-memory store (zero disk I/O; used when no [memories.*] binding is configured).</summary>
public sealed class InMemoryStoreBackend(string storeName, MemoryKind kind) : IMemoryStoreBackend
{
    private readonly List<string> _canonical = [];
    private readonly List<(string ProposedBy, string Entry)> _staged = [];
    private readonly object _lock = new();

    public string StoreName => storeName;
    public MemoryKind Kind => kind;
    public string BackendDescription => "in_memory";

    public IReadOnlyList<string> ReadAll() { lock (_lock) return _canonical.ToList(); }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        var all = ReadAll();
        if (string.IsNullOrWhiteSpace(queryText) || all.Count <= topK) return all;
        return all.OrderByDescending(e => LexicalSimilarity.Score(queryText, e)).Take(topK).ToList();
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        lock (_lock)
            _canonical.Add(string.IsNullOrWhiteSpace(key) ? content : $"{key}: {content}");
    }

    public void Propose(string content, string author) { lock (_lock) _staged.Add((author, content)); }
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() { lock (_lock) return _staged.ToList(); }
    public void ClearStaged() { lock (_lock) _staged.Clear(); }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        lock (_lock)
        {
            if (index < 0 || index >= _staged.Count) return 0;
            var (_, entry) = _staged[index];
            if (promote) _canonical.Add(entry);
            _staged.RemoveAt(index);
            return promote ? 1 : 0;
        }
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        lock (_lock)
        {
            var idx = _staged.FindIndex(s => string.Equals(s.Entry, entry, StringComparison.Ordinal));
            _canonical.Add(entry);
            if (idx >= 0) _staged.RemoveAt(idx);
            return 1;
        }
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        int promoted = 0;
        lock (_lock)
        {
            foreach (var (by, entry) in _staged)
            {
                if (filter is null || filter(entry))
                {
                    _canonical.Add(entry);
                    promoted++;
                }
            }
            _staged.Clear();
        }
        return promoted;
    }
}

/// <summary>Concrete `kv` backend: atomic JSON key-value store persisted to disk.</summary>
public sealed class JsonFileKvMemoryBackend : IMemoryStoreBackend
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly Dictionary<string, KvRecord> _data = new(StringComparer.Ordinal);
    private readonly List<(string ProposedBy, string Entry)> _staged = [];

    private sealed record KvRecord(string Value, string UpdatedBy, DateTimeOffset UpdatedAt);

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Kv;
    public string BackendDescription => $"json_kv ({_filePath})";

    public JsonFileKvMemoryBackend(string storeName, string filePath)
    {
        StoreName = storeName;
        _filePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        if (File.Exists(filePath))
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, KvRecord>>(File.ReadAllText(filePath));
            if (loaded is not null)
                foreach (var (k, v) in loaded) _data[k] = v;
        }
        _staged.AddRange(AtomicFileIO.LoadStagedSidecar(_filePath + ".staged.json"));
    }

    public IReadOnlyList<string> ReadAll()
    {
        lock (_lock) return _data.Select(kv => $"{kv.Key} = {kv.Value.Value}").ToList();
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        lock (_lock)
        {
            if (_data.TryGetValue(queryText.Trim(), out var exact))
                return [$"{queryText.Trim()} = {exact.Value}"];
            return _data
                .Select(kv => $"{kv.Key} = {kv.Value.Value}")
                .OrderByDescending(s => LexicalSimilarity.Score(queryText, s))
                .Take(topK)
                .ToList();
        }
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        lock (_lock)
        {
            var k = string.IsNullOrWhiteSpace(key) ? $"entry_{_data.Count + 1}" : key;
            _data[k] = new KvRecord(content, author, DateTimeOffset.UtcNow);
            PersistLocked();
        }
    }

    public void Propose(string content, string author)
    {
        lock (_lock)
        {
            _staged.Add((author, content));
            AtomicFileIO.SaveStagedSidecar(_filePath + ".staged.json", _staged);
        }
    }
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() { lock (_lock) return _staged.ToList(); }
    public void ClearStaged()
    {
        lock (_lock)
        {
            _staged.Clear();
            AtomicFileIO.SaveStagedSidecar(_filePath + ".staged.json", _staged);
        }
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        int n = 0;
        lock (_lock)
        {
            foreach (var (by, entry) in _staged)
            {
                if (filter is null || filter(entry))
                {
                    _data[$"curated_{_data.Count + 1}"] = new KvRecord(entry, by, DateTimeOffset.UtcNow);
                    n++;
                }
            }
            _staged.Clear();
            PersistLocked();
            AtomicFileIO.SaveStagedSidecar(_filePath + ".staged.json", _staged);
        }
        return n;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        lock (_lock)
        {
            if (index < 0 || index >= _staged.Count) return 0;
            var (by, entry) = _staged[index];
            if (promote)
            {
                _data[$"curated_{_data.Count + 1}"] = new KvRecord(entry, by, DateTimeOffset.UtcNow);
                PersistLocked();
            }
            _staged.RemoveAt(index);
            AtomicFileIO.SaveStagedSidecar(_filePath + ".staged.json", _staged);
            return promote ? 1 : 0;
        }
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        lock (_lock)
        {
            var idx = _staged.FindIndex(s => string.Equals(s.Entry, entry, StringComparison.Ordinal));
            var author = idx >= 0 ? _staged[idx].ProposedBy : curator;
            _data[$"curated_{_data.Count + 1}"] = new KvRecord(entry, author, DateTimeOffset.UtcNow);
            PersistLocked();
            if (idx >= 0)
            {
                _staged.RemoveAt(idx);
                AtomicFileIO.SaveStagedSidecar(_filePath + ".staged.json", _staged);
            }
            return 1;
        }
    }

    private void PersistLocked()
        => AtomicFileIO.WriteAllTextAtomic(_filePath, JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true }));
}

internal static class AtomicFileIO
{
    private sealed record StagedDto(string ProposedBy, string Entry);

    public static void WriteAllTextAtomic(string path, string content)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, full, overwrite: true);
    }

    public static List<(string ProposedBy, string Entry)> LoadStagedSidecar(string sidecarPath)
    {
        if (!File.Exists(sidecarPath)) return [];
        var raw = File.ReadAllText(sidecarPath);
        var list = JsonSerializer.Deserialize<List<StagedDto>>(raw) ?? [];
        return list.Select(s => (s.ProposedBy, s.Entry)).ToList();
    }

    public static void SaveStagedSidecar(string sidecarPath, IReadOnlyList<(string ProposedBy, string Entry)> staged)
    {
        if (staged.Count == 0)
        {
            if (File.Exists(sidecarPath)) File.Delete(sidecarPath);
            return;
        }
        var dtos = staged.Select(s => new StagedDto(s.ProposedBy, s.Entry)).ToList();
        WriteAllTextAtomic(sidecarPath, JsonSerializer.Serialize(dtos, new JsonSerializerOptions { WriteIndented = true }));
    }
}

/// <summary>Concrete `log` backend: append-only SHA-256 hash-chained JSONL audit log.</summary>
public sealed class HashChainedJsonlLogBackend : IMemoryStoreBackend
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private string _lastHash = "GENESIS";
    private readonly List<LogRow> _rows = [];

    public sealed record LogRow(int Seq, DateTimeOffset Timestamp, string Author, string Entry, string PrevSha256, string EntrySha256);

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Log;
    public string BackendDescription => $"jsonl_hash_log ({_filePath})";

    public HashChainedJsonlLogBackend(string storeName, string filePath)
    {
        StoreName = storeName;
        _filePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        if (File.Exists(filePath))
        {
            foreach (var line in File.ReadAllLines(filePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var row = JsonSerializer.Deserialize<LogRow>(line);
                if (row is not null) { _rows.Add(row); _lastHash = row.EntrySha256; }
            }
        }
    }

    public IReadOnlyList<string> ReadAll() { lock (_lock) return _rows.Select(r => $"[#{r.Seq} sha={r.EntrySha256[..8]}] {r.Entry}").ToList(); }
    public IReadOnlyList<string> Query(string queryText, int topK = 5) => ReadAll().TakeLast(topK).ToList();

    public void WriteOrAppend(string? key, string content, string author)
    {
        lock (_lock)
        {
            int seq = _rows.Count + 1;
            var ts = DateTimeOffset.UtcNow;
            var hash = ComputeRowHash(seq, author, content, _lastHash);
            var row = new LogRow(seq, ts, author, content, _lastHash, hash);
            _rows.Add(row);
            _lastHash = hash;
            File.AppendAllText(_filePath, JsonSerializer.Serialize(row) + Environment.NewLine);
        }
    }

    public bool VerifyHashChain()
    {
        lock (_lock)
        {
            if (!File.Exists(_filePath)) return _rows.Count == 0;
            string prev = "GENESIS";
            foreach (var line in File.ReadAllLines(_filePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var r = JsonSerializer.Deserialize<LogRow>(line);
                if (r is null) return false;
                if (r.PrevSha256 != prev) return false;
                if (r.EntrySha256 != ComputeRowHash(r.Seq, r.Author, r.Entry, prev)) return false;
                prev = r.EntrySha256;
            }
            return true;
        }
    }

    public void Propose(string content, string author) => throw new InvalidOperationException("Append-only log does not support staging proposals.");
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() => [];
    public int CurateStaged(Func<string, bool>? filter = null) => 0;
    public void ClearStaged() { }

    private static string ComputeRowHash(int seq, string author, string entry, string prevHash)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{seq}|{author}|{entry}|{prevHash}"))).ToLowerInvariant();
}

/// <summary>Concrete `artifact` backend: content-addressed immutable files keyed by SHA-256.</summary>
public sealed class ContentAddressedArtifactBackend : IMemoryStoreBackend
{
    private readonly string _dirPath;
    private readonly string _indexPath;
    private readonly object _lock = new();
    private readonly List<ArtifactMeta> _index = [];
    private readonly List<(string ProposedBy, string Entry)> _staged = [];

    private sealed record ArtifactMeta(string Name, string Sha256, string Author, DateTimeOffset CreatedAt);

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Artifact;
    public string BackendDescription => $"artifact_dir ({_dirPath})";

    public ContentAddressedArtifactBackend(string storeName, string dirPath)
    {
        StoreName = storeName;
        _dirPath = dirPath;
        _indexPath = Path.Combine(dirPath, "index.json");
        Directory.CreateDirectory(dirPath);
        if (File.Exists(_indexPath))
        {
            var loaded = JsonSerializer.Deserialize<List<ArtifactMeta>>(File.ReadAllText(_indexPath));
            if (loaded is not null) _index.AddRange(loaded);
        }
        _staged.AddRange(AtomicFileIO.LoadStagedSidecar(Path.Combine(_dirPath, "staged.json")));
    }

    public IReadOnlyList<string> ReadAll()
    {
        lock (_lock)
        {
            return _index.Select(m =>
            {
                var blobPath = Path.Combine(_dirPath, $"{m.Sha256}.txt");
                var text = File.Exists(blobPath) ? File.ReadAllText(blobPath) : "";
                return $"[{m.Name}@{m.Sha256[..8]}] {text}";
            }).ToList();
        }
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
        => ReadAll().OrderByDescending(x => LexicalSimilarity.Score(queryText, x)).Take(topK).ToList();

    public void WriteOrAppend(string? key, string content, string author)
    {
        lock (_lock)
        {
            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
            var blobPath = Path.Combine(_dirPath, $"{sha}.txt");
            if (!File.Exists(blobPath)) File.WriteAllText(blobPath, content, Encoding.UTF8);

            var name = string.IsNullOrWhiteSpace(key) ? $"doc_{_index.Count + 1}" : key;
            if (!_index.Any(m => m.Sha256 == sha && m.Name == name))
            {
                _index.Add(new ArtifactMeta(name, sha, author, DateTimeOffset.UtcNow));
                AtomicFileIO.WriteAllTextAtomic(_indexPath, JsonSerializer.Serialize(_index, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }

    public void Propose(string content, string author)
    {
        lock (_lock)
        {
            _staged.Add((author, content));
            AtomicFileIO.SaveStagedSidecar(Path.Combine(_dirPath, "staged.json"), _staged);
        }
    }
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() { lock (_lock) return _staged.ToList(); }
    public void ClearStaged()
    {
        lock (_lock)
        {
            _staged.Clear();
            AtomicFileIO.SaveStagedSidecar(Path.Combine(_dirPath, "staged.json"), _staged);
        }
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        int n = 0;
        lock (_lock)
        {
            foreach (var (by, entry) in _staged)
            {
                if (filter is null || filter(entry))
                {
                    WriteOrAppend($"curated_{_index.Count + 1}", entry, by);
                    n++;
                }
            }
            _staged.Clear();
            AtomicFileIO.SaveStagedSidecar(Path.Combine(_dirPath, "staged.json"), _staged);
        }
        return n;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        lock (_lock)
        {
            if (index < 0 || index >= _staged.Count) return 0;
            var (by, entry) = _staged[index];
            if (promote) WriteOrAppend($"curated_{_index.Count + 1}", entry, by);
            _staged.RemoveAt(index);
            AtomicFileIO.SaveStagedSidecar(Path.Combine(_dirPath, "staged.json"), _staged);
            return promote ? 1 : 0;
        }
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        lock (_lock)
        {
            var idx = _staged.FindIndex(s => string.Equals(s.Entry, entry, StringComparison.Ordinal));
            var author = idx >= 0 ? _staged[idx].ProposedBy : curator;
            WriteOrAppend($"curated_{_index.Count + 1}", entry, author);
            if (idx >= 0)
            {
                _staged.RemoveAt(idx);
                AtomicFileIO.SaveStagedSidecar(Path.Combine(_dirPath, "staged.json"), _staged);
            }
            return 1;
        }
    }
}

/// <summary>
/// Concrete `semantic` vector backend: persists dense embeddings generated via Microsoft Foundry
/// (e.g., `text-embedding-3-small`) to a JSON vector store with cosine similarity search and quarantined staging!
/// Falls back gracefully to lexical cosine when offline.
/// </summary>
public sealed class FoundrySemanticMemoryBackend : IMemoryStoreBackend
{
    private readonly string _filePath;
    private readonly Func<string, string, float[]?>? _embedder;
    private readonly string? _embeddingDeployment;
    private readonly object _lock = new();
    private readonly List<VectorEntry> _canonical = [];
    private readonly List<StagedProposal> _staged = [];

    private sealed record VectorEntry(string Id, string Content, string Author, float[]? Embedding);
    private sealed record StagedProposal(string ProposedBy, string Entry);
    private sealed record PersistedStore(List<VectorEntry> Canonical, List<StagedProposal> Staged);

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Semantic;
    public string BackendDescription => _embeddingDeployment is not null
        ? $"foundry_embeddings ({_embeddingDeployment} -> {_filePath})"
        : $"local_semantic ({_filePath})";

    public FoundrySemanticMemoryBackend(string storeName, string filePath, Func<string, string, float[]?>? embedder = null, string? embeddingDeployment = null)
    {
        StoreName = storeName;
        _filePath = filePath;
        _embedder = embedder;
        _embeddingDeployment = embeddingDeployment;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        if (File.Exists(filePath))
        {
            var loaded = JsonSerializer.Deserialize<PersistedStore>(File.ReadAllText(filePath));
            if (loaded is not null)
            {
                _canonical.AddRange(loaded.Canonical);
                _staged.AddRange(loaded.Staged);
            }
        }
    }

    public IReadOnlyList<string> ReadAll() { lock (_lock) return _canonical.Select(c => c.Content).ToList(); }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        var qVec = TryEmbed(queryText);
        lock (_lock)
        {
            if (qVec is not null && _canonical.Any(c => c.Embedding is not null))
            {
                return _canonical
                    .OrderByDescending(c => c.Embedding is not null ? Cosine(qVec, c.Embedding) : LexicalSimilarity.Score(queryText, c.Content))
                    .Take(topK)
                    .Select(c => c.Content)
                    .ToList();
            }
            return _canonical
                .OrderByDescending(c => LexicalSimilarity.Score(queryText, c.Content))
                .Take(topK)
                .Select(c => c.Content)
                .ToList();
        }
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        var vec = TryEmbed(content);
        lock (_lock)
        {
            if (_canonical.Any(c => string.Equals(c.Content, content, StringComparison.Ordinal))) return;
            _canonical.Add(new VectorEntry(key ?? $"v_{_canonical.Count + 1}", content, author, vec));
            PersistLocked();
        }
    }

    public void Propose(string content, string author)
    {
        lock (_lock)
        {
            _staged.Add(new StagedProposal(author, content));
            PersistLocked();
        }
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
    {
        lock (_lock) return _staged.Select(s => (s.ProposedBy, s.Entry)).ToList();
    }

    public void ClearStaged() { lock (_lock) { _staged.Clear(); PersistLocked(); } }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        List<StagedProposal> snapshot;
        lock (_lock)
        {
            snapshot = _staged.ToList();
            _staged.Clear();
            PersistLocked();
        }
        int promoted = 0;
        foreach (var p in snapshot)
        {
            if (filter is null || filter(p.Entry))
            {
                WriteOrAppend(null, p.Entry, p.ProposedBy);
                promoted++;
            }
        }
        return promoted;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        StagedProposal target;
        lock (_lock)
        {
            if (index < 0 || index >= _staged.Count) return 0;
            target = _staged[index];
        }
        var vec = promote ? TryEmbed(target.Entry) : null;
        lock (_lock)
        {
            var curIdx = _staged.FindIndex(s => s.ProposedBy == target.ProposedBy && s.Entry == target.Entry);
            if (curIdx < 0) return 0;
            if (promote && !_canonical.Any(c => string.Equals(c.Content, target.Entry, StringComparison.Ordinal)))
                _canonical.Add(new VectorEntry($"v_{_canonical.Count + 1}", target.Entry, target.ProposedBy, vec));
            _staged.RemoveAt(curIdx);
            PersistLocked();
            return promote ? 1 : 0;
        }
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        var vec = TryEmbed(entry);
        lock (_lock)
        {
            var curIdx = _staged.FindIndex(s => string.Equals(s.Entry, entry, StringComparison.Ordinal));
            var author = curIdx >= 0 ? _staged[curIdx].ProposedBy : curator;
            if (!_canonical.Any(c => string.Equals(c.Content, entry, StringComparison.Ordinal)))
                _canonical.Add(new VectorEntry($"v_{_canonical.Count + 1}", entry, author, vec));
            if (curIdx >= 0) _staged.RemoveAt(curIdx);
            PersistLocked();
            return 1;
        }
    }

    private float[]? TryEmbed(string text)
    {
        if (_embedder is null || string.IsNullOrWhiteSpace(_embeddingDeployment)) return null;
        try
        {
            return _embedder(_embeddingDeployment, text);
        }
        catch
        {
            return null;
        }
    }

    private static double Cosine(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < n; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return (na == 0 || nb == 0) ? 0.0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private void PersistLocked()
        => AtomicFileIO.WriteAllTextAtomic(_filePath, JsonSerializer.Serialize(new PersistedStore(_canonical, _staged), new JsonSerializerOptions { WriteIndented = true }));
}

public static class MemoryBackendFactory
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string,
        Func<string, MemoryKind, MemoryBindingEntry, string, Func<string, string, float[]?>?, IMemoryStoreBackend>> _registry =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(
        string backendName,
        Func<string, MemoryKind, MemoryBindingEntry, string, Func<string, string, float[]?>?, IMemoryStoreBackend> factory)
        => _registry[backendName] = factory;

    public static IMemoryStoreBackend Create(
        string storeName,
        MemoryKind kind,
        MemoryBindingEntry? binding,
        string baseDirectory,
        Func<string, string, float[]?>? embedder = null)
    {
        if (binding is null || binding.Backend == "in_memory")
            return new InMemoryStoreBackend(storeName, kind);

        if (_registry.TryGetValue(binding.Backend, out var customFactory))
            return customFactory(storeName, kind, binding, baseDirectory, embedder);

        string ResolvePath(string fallbackFile)
        {
            var rel = string.IsNullOrWhiteSpace(binding.Path) ? fallbackFile : binding.Path;
            return Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(baseDirectory, rel));
        }

        return binding.Backend switch
        {
            "json_kv" => new JsonFileKvMemoryBackend(storeName, ResolvePath($"data/{storeName}.json")),
            "jsonl_hash_log" => new HashChainedJsonlLogBackend(storeName, ResolvePath($"data/{storeName}.jsonl")),
            "artifact_dir" => new ContentAddressedArtifactBackend(storeName, ResolvePath($"data/{storeName}")),
            "foundry_embeddings" => new FoundrySemanticMemoryBackend(storeName, ResolvePath($"data/{storeName}.vectors.json"), embedder, binding.Deployment),
            "git_memory_graph" => GitMemoryGraphBackend.FromBinding(storeName, binding, baseDirectory),
            _ => throw new InvalidOperationException($"Unsupported memory backend '{binding.Backend}' for store '{storeName}'.")
        };
    }
}

internal static class LexicalSimilarity
{
    public static double Score(string a, string b)
    {
        var ta = Tokenize(a);
        var tb = Tokenize(b);
        if (ta.Count == 0 || tb.Count == 0) return 0.0;
        int overlap = ta.Count(tb.Contains);
        return overlap / Math.Sqrt((double)ta.Count * tb.Count);
    }

    private static HashSet<string> Tokenize(string s)
        => Regex.Matches(s.ToLowerInvariant(), "[a-z0-9_]+").Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
}
