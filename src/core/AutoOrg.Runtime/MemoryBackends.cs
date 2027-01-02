using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public interface IMemoryStoreBackend
{
    string StoreName { get; }
    MemoryKind Kind { get; }
    string BackendDescription { get; }
    string Capabilities => "backend-defined durability; quarantined proposals; single-writer curation";

    IReadOnlyList<string> ReadAll();
    IReadOnlyList<string> Query(string queryText, int topK = 5);
    void WriteOrAppend(string? key, string content, string author);
    void Propose(string content, string author);
    IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged();
    int CurateStaged(Func<string, bool>? filter = null);
    void ClearStaged();

    int CurateStagedAtIndex(int index, bool promote)
        => throw new NotSupportedException("This backend does not support proposal curation by identity.");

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
    private readonly Dictionary<string, int> _keys = new(StringComparer.Ordinal);
    private readonly List<(string ProposedBy, string Entry)> _staged = [];
    private readonly object _lock = new();

    public string StoreName => storeName;
    public MemoryKind Kind => kind;
    public string BackendDescription => "in_memory";
    public string Capabilities => "volatile; atomic curation; quarantined proposals";

    public IReadOnlyList<string> ReadAll() { lock (_lock) return _canonical.ToList(); }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        var all = ReadAll();
        if (topK <= 0) return [];
        lock (_lock)
            if (Kind == MemoryKind.Kv && _keys.TryGetValue(queryText.Trim(), out var index)) return [_canonical[index]];
        return all.OrderByDescending(e => LexicalSimilarity.Score(queryText, e)).Take(topK).ToList();
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        lock (_lock)
        {
            var value = string.IsNullOrWhiteSpace(key) ? content : $"{key}: {content}";
            if (Kind == MemoryKind.Kv && key is not null && _keys.TryGetValue(key, out var index)) _canonical[index] = value;
            else
            {
                if (Kind == MemoryKind.Kv && key is not null) _keys[key] = _canonical.Count;
                _canonical.Add(value);
            }
        }
    }

    public void Propose(string content, string author) { lock (_lock) _staged.Add((author, content)); }
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() { lock (_lock) return _staged.ToList(); }
    public void ClearStaged() { lock (_lock) _staged.Clear(); }

    public bool TryCurateStagedAtIndex(int index, (string ProposedBy, string Entry) expectedProposal, bool promote)
    {
        lock (_lock)
        {
            if (index < 0 || index >= _staged.Count || _staged[index] != expectedProposal) return false;
            CurateStagedAtIndex(index, promote);
            return true;
        }
    }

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
            foreach (var proposal in _staged.ToArray())
            {
                var accepted = filter is null || filter(proposal.Entry);
                var index = _staged.IndexOf(proposal);
                if (index >= 0) promoted += CurateStagedAtIndex(index, accepted);
            }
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
    private sealed record Proposal(string ProposedBy, string Entry);
    private sealed record Store(Dictionary<string, KvRecord> Canonical, List<Proposal> Staged);
    private string _committed = "";

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Kv;
    public string BackendDescription => $"json_kv ({_filePath})";
    public string Capabilities => "durable atomic JSON replacement; atomic curation; quarantined proposals; single-writer";

    public JsonFileKvMemoryBackend(string storeName, string filePath)
    {
        StoreName = storeName;
        _filePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        if (File.Exists(filePath))
        {
            Restore(AtomicFileIO.ReadAllText(filePath));
        }
        _committed = Serialize();
    }

    public IReadOnlyList<string> ReadAll()
    {
        lock (_lock) return _data.Select(kv => $"{kv.Key} = {kv.Value.Value}").ToList();
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        if (topK <= 0) return [];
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
            var k = string.IsNullOrWhiteSpace(key) ? $"entry_{Guid.NewGuid():N}" : key;
            _data[k] = new KvRecord(content, author, DateTimeOffset.UtcNow);
            PersistLocked();
        }
    }

    public void Propose(string content, string author)
    {
        lock (_lock)
        {
            _staged.Add((author, content));
            PersistLocked();
        }
    }
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() { lock (_lock) return _staged.ToList(); }
    public void ClearStaged()
    {
        lock (_lock)
        {
            _staged.Clear();
            PersistLocked();
        }
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        int n = 0;
        lock (_lock)
        {
            foreach (var proposal in _staged.ToArray())
            {
                var accepted = filter is null || filter(proposal.Entry);
                var index = _staged.IndexOf(proposal);
                if (index >= 0) n += CurateStagedAtIndex(index, accepted);
            }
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
                _data[$"curated_{Guid.NewGuid():N}"] = new KvRecord(entry, by, DateTimeOffset.UtcNow);
            }
            _staged.RemoveAt(index);
            PersistLocked();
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
            _data[$"curated_{Guid.NewGuid():N}"] = new KvRecord(entry, author, DateTimeOffset.UtcNow);
            if (idx >= 0)
            {
                _staged.RemoveAt(idx);
            }
            PersistLocked();
            return 1;
        }
    }

    private string Serialize() => JsonSerializer.Serialize(new Store(_data, _staged.Select(p => new Proposal(p.ProposedBy, p.Entry)).ToList()));
    private void Restore(string json)
    {
        var stored = MemoryStoreJson.ParseEnvelope<Store>(StoreName, _filePath, json, JsonValueKind.Object);
        _data.Clear();
        foreach (var (k, v) in stored.Canonical) _data[k] = v;
        _staged.Clear();
        _staged.AddRange(stored.Staged.Select(p => (p.ProposedBy, p.Entry)));
    }
    private void PersistLocked()
    {
        var next = Serialize();
        try { AtomicFileIO.WriteAllText(_filePath, next); }
        catch { Restore(_committed); throw; }
        _committed = next;
    }
}

internal static class MemoryStoreJson
{
    public static TStore ParseEnvelope<TStore>(
        string storeName,
        string filePath,
        string json,
        JsonValueKind expectedCanonicalKind)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("Canonical", out var canonicalEl)
                || canonicalEl.ValueKind != expectedCanonicalKind
                || !root.TryGetProperty("Staged", out var stagedEl)
                || stagedEl.ValueKind != JsonValueKind.Array)
            {
                var canonicalShape = expectedCanonicalKind == JsonValueKind.Object ? "{...}" : "[...]";
                throw new InvalidDataException(
                    $"Invalid memory store format for '{storeName}' at '{filePath}': expected JSON object with 'Canonical' ({canonicalShape}) and 'Staged' ([...]).");
            }

            return root.Deserialize<TStore>()
                ?? throw new InvalidDataException(
                    $"Invalid memory store format for '{storeName}' at '{filePath}': failed to deserialize store payload.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Invalid JSON in memory store '{storeName}' at '{filePath}': {ex.Message}", ex);
        }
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
    public string Capabilities => "durable append-only hash log; no proposals; latest-N chronological retrieval; single-writer";

    public HashChainedJsonlLogBackend(string storeName, string filePath)
    {
        StoreName = storeName;
        _filePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        if (File.Exists(filePath))
        {
            foreach (var line in AtomicFileIO.ReadAllText(filePath).Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var row = JsonSerializer.Deserialize<LogRow>(line);
                if (row is not null) { _rows.Add(row); _lastHash = row.EntrySha256; }
            }
        }
    }

    public IReadOnlyList<string> ReadAll() { lock (_lock) return _rows.Select(r => $"[#{r.Seq} sha={r.EntrySha256[..8]}] {r.Entry}").ToList(); }
    public IReadOnlyList<string> Query(string queryText, int topK = 5) => topK <= 0 ? [] : ReadAll().TakeLast(topK).ToList();

    public void WriteOrAppend(string? key, string content, string author)
    {
        lock (_lock)
        {
            int seq = _rows.Count + 1;
            var ts = DateTimeOffset.UtcNow;
            var hash = ComputeRowHash(seq, author, content, _lastHash);
            var row = new LogRow(seq, ts, author, content, _lastHash, hash);
            AtomicFileIO.AppendAllText(_filePath, JsonSerializer.Serialize(row) + Environment.NewLine);
            _rows.Add(row);
            _lastHash = hash;
        }
    }

    public bool VerifyHashChain()
    {
        lock (_lock)
        {
            if (!File.Exists(_filePath)) return _rows.Count == 0;
            string prev = "GENESIS";
            foreach (var line in AtomicFileIO.ReadAllText(_filePath).Split('\n'))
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
    private sealed record Proposal(string ProposedBy, string Entry);
    private sealed record Store(List<ArtifactMeta> Canonical, List<Proposal> Staged);
    private string _committed = "";

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Artifact;
    public string BackendDescription => $"artifact_dir ({_dirPath})";
    public string Capabilities => "durable content-addressed artifacts; atomic index/proposal curation; quarantined proposals; single-writer";

    public ContentAddressedArtifactBackend(string storeName, string dirPath)
    {
        StoreName = storeName;
        _dirPath = dirPath;
        _indexPath = Path.Combine(dirPath, "index.json");
        Directory.CreateDirectory(dirPath);
        if (File.Exists(_indexPath))
        {
            Restore(AtomicFileIO.ReadAllText(_indexPath));
        }
        _committed = Serialize();
    }

    public IReadOnlyList<string> ReadAll()
    {
        lock (_lock)
        {
            return _index.Select(m =>
            {
                var blobPath = Path.Combine(_dirPath, $"{m.Sha256}.txt");
                var text = File.Exists(blobPath) ? AtomicFileIO.ReadAllText(blobPath) : "";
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
            AddArtifact(key, content, author);
            PersistLocked();
        }
    }
    private void AddArtifact(string? key, string content, string author)
    {
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        var blobPath = Path.Combine(_dirPath, $"{sha}.txt");
        if (!File.Exists(blobPath)) AtomicFileIO.WriteAllText(blobPath, content);
        var name = string.IsNullOrWhiteSpace(key) ? $"doc_{Guid.NewGuid():N}" : key;
        if (!_index.Any(m => m.Sha256 == sha && m.Name == name))
            _index.Add(new ArtifactMeta(name, sha, author, DateTimeOffset.UtcNow));
    }

    public void Propose(string content, string author)
    {
        lock (_lock)
        {
            _staged.Add((author, content));
            PersistLocked();
        }
    }
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() { lock (_lock) return _staged.ToList(); }
    public void ClearStaged()
    {
        lock (_lock)
        {
            _staged.Clear();
            PersistLocked();
        }
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        int n = 0;
        lock (_lock)
        {
            foreach (var proposal in _staged.ToArray())
            {
                var accepted = filter is null || filter(proposal.Entry);
                var index = _staged.IndexOf(proposal);
                if (index >= 0) n += CurateStagedAtIndex(index, accepted);
            }
        }
        return n;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        lock (_lock)
        {
            if (index < 0 || index >= _staged.Count) return 0;
            var (by, entry) = _staged[index];
            if (promote) AddArtifact(null, entry, by);
            _staged.RemoveAt(index);
            PersistLocked();
            return promote ? 1 : 0;
        }
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        lock (_lock)
        {
            var idx = _staged.FindIndex(s => string.Equals(s.Entry, entry, StringComparison.Ordinal));
            if (idx >= 0) return CurateStagedAtIndex(idx, true);
            WriteOrAppend(null, entry, curator);
            return 1;
        }
    }
    private string Serialize() => JsonSerializer.Serialize(new Store(_index, _staged.Select(p => new Proposal(p.ProposedBy, p.Entry)).ToList()));
    private void Restore(string json)
    {
        var stored = MemoryStoreJson.ParseEnvelope<Store>(StoreName, _indexPath, json, JsonValueKind.Array);
        _index.Clear(); _index.AddRange(stored.Canonical);
        _staged.Clear(); _staged.AddRange(stored.Staged.Select(p => (p.ProposedBy, p.Entry)));
    }
    private void PersistLocked()
    {
        var next = Serialize();
        try { AtomicFileIO.WriteAllText(_indexPath, next); }
        catch { Restore(_committed); throw; }
        _committed = next;
    }
}

/// <summary>
/// Concrete `semantic` vector backend: persists dense embeddings generated via Microsoft Foundry
/// (e.g., `text-embedding-3-small`) to a JSON vector store with cosine similarity search and quarantined staging!
/// Uses lexical cosine only when no embedding provider is configured.
/// </summary>
public sealed class FoundrySemanticMemoryBackend : IMemoryStoreBackend
{
    private readonly string _filePath;
    private readonly Func<string, string, float[]?>? _embedder;
    private readonly string? _embeddingDeployment;
    private readonly object _lock = new();
    private readonly List<VectorEntry> _canonical = [];
    private readonly List<StagedProposal> _staged = [];
    private string _committed = "";

    private sealed record VectorEntry(string Id, string Content, string Author, float[]? Embedding);
    private sealed record StagedProposal(string Id, string ProposedBy, string Entry);
    private sealed record PersistedStore(List<VectorEntry> Canonical, List<StagedProposal> Staged);

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Semantic;
    public string BackendDescription => _embeddingDeployment is not null
        ? $"foundry_embeddings ({_embeddingDeployment} -> {_filePath})"
        : $"local_semantic ({_filePath})";
    public string Capabilities => "durable atomic JSON replacement; atomic curation; configured embedding failures raise; lexical offline";

    public FoundrySemanticMemoryBackend(string storeName, string filePath, Func<string, string, float[]?>? embedder = null, string? embeddingDeployment = null)
    {
        StoreName = storeName;
        _filePath = filePath;
        _embedder = embedder;
        _embeddingDeployment = embeddingDeployment;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        if (File.Exists(filePath))
        {
            var loaded = MemoryStoreJson.ParseEnvelope<PersistedStore>(StoreName, _filePath, AtomicFileIO.ReadAllText(filePath), JsonValueKind.Array);
            _canonical.AddRange(loaded.Canonical);
            _staged.AddRange(loaded.Staged);
        }
        _committed = JsonSerializer.Serialize(new PersistedStore(_canonical, _staged));
    }

    public IReadOnlyList<string> ReadAll() { lock (_lock) return _canonical.Select(c => c.Content).ToList(); }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        if (topK <= 0) return [];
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
            _staged.Add(new StagedProposal(Guid.NewGuid().ToString("N"), author, content));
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
        lock (_lock)
        {
            int promoted = 0;
            foreach (var p in _staged.ToArray())
            {
                var accepted = filter is null || filter(p.Entry);
                var index = _staged.IndexOf(p);
                if (index >= 0) promoted += CurateStagedAtIndex(index, accepted);
            }
            return promoted;
        }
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
            var curIdx = _staged.FindIndex(s => s.Id == target.Id);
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
        if (_embedder is null) return null;
        var vector = EmbeddingPolicy.Validate(_embedder(_embeddingDeployment ?? "", text));
        lock (_lock)
            if (_canonical.FirstOrDefault(c => c.Embedding is not null)?.Embedding is { } existing && existing.Length != vector.Length)
                throw new InvalidOperationException("Configured embedding provider returned an inconsistent vector dimension.");
        return vector;
    }

    private static double Cosine(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < n; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return (na == 0 || nb == 0) ? 0.0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private void PersistLocked()
    {
        var next = JsonSerializer.Serialize(new PersistedStore(_canonical, _staged));
        try { AtomicFileIO.WriteAllText(_filePath, next); }
        catch
        {
            var old = JsonSerializer.Deserialize<PersistedStore>(_committed)!;
            _canonical.Clear(); _canonical.AddRange(old.Canonical);
            _staged.Clear(); _staged.AddRange(old.Staged);
            throw;
        }
        _committed = next;
    }
}

public static class EmbeddingPolicy
{
    public static float[] Validate(float[]? vector, int? dimensions = null)
    {
        if (vector is null || vector.Length == 0 || (dimensions is { } count && vector.Length != count)
            || vector.Any(v => !float.IsFinite(v)) || !vector.Any(v => v != 0))
            throw new InvalidOperationException("Configured embedding provider returned an invalid embedding vector.");
        return vector;
    }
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
        => Create(storeName, kind, binding, baseDirectory, embedder, null);

    public static IMemoryStoreBackend Create(
        string storeName,
        MemoryKind kind,
        MemoryBindingEntry? binding,
        string baseDirectory,
        Func<string, string, float[]?>? embedder, RuntimeProviders? plugins)
    {
        binding ??= new MemoryBindingEntry("in_memory");
        if (plugins == null && binding.Backend == "in_memory")
            return new InMemoryStoreBackend(storeName, kind);

        if ((plugins?.Memory.GetValueOrDefault(binding.Backend) ?? _registry.GetValueOrDefault(binding.Backend)) is { } customFactory)
            return customFactory(storeName, kind, binding, baseDirectory, embedder);

        return OpenLocal(storeName, kind, binding, baseDirectory, embedder);
    }

    public static void RegisterDefaults(RuntimeProviders providers)
    {
        foreach (var name in new[] { "in_memory", "json_kv", "jsonl_hash_log", "artifact_dir", "foundry_embeddings", "git_memory_graph" })
            providers.RegisterMemory(name, OpenLocal);
    }

    private static IMemoryStoreBackend OpenLocal(string storeName, MemoryKind kind, MemoryBindingEntry binding,
        string baseDirectory, Func<string, string, float[]?>? embedder)
    {
        string ResolvePath(string fallbackFile)
        {
            var rel = string.IsNullOrWhiteSpace(binding.Path) ? fallbackFile : binding.Path;
            return Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(baseDirectory, rel));
        }

        return binding.Backend switch
        {
            "in_memory" => new InMemoryStoreBackend(storeName, kind),
            "json_kv" => new JsonFileKvMemoryBackend(storeName, ResolvePath($"data/{storeName}.json")),
            "jsonl_hash_log" => new HashChainedJsonlLogBackend(storeName, ResolvePath($"data/{storeName}.jsonl")),
            "artifact_dir" => new ContentAddressedArtifactBackend(storeName, ResolvePath($"data/{storeName}")),
            "foundry_embeddings" => new FoundrySemanticMemoryBackend(storeName, ResolvePath($"data/{storeName}.vectors.json"), embedder, binding.Deployment),
            "git_memory_graph" => GitMemoryGraphBackend.FromBinding(storeName, binding, baseDirectory),
            _ => throw new InvalidOperationException($"Unsupported memory backend '{binding.Backend}' for store '{storeName}'.")
        };
    }
}

public static class LexicalSimilarity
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
