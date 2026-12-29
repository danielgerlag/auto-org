using System.Globalization;
using System.Security.Cryptography;

namespace AutoOrg.Runtime;

/// <summary>A flat document in a partitioned document store. Field values are <c>string</c>, <c>long</c>, or <c>bool</c>.</summary>
public sealed record InboxDocument(string Pk, string Id, IReadOnlyDictionary<string, object?> Fields, string? ETag)
{
    public string Str(string field) => Fields.TryGetValue(field, out var v) && v is string s ? s : "";

    public long Long(string field) => Fields.TryGetValue(field, out var v) ? v switch
    {
        long l => l,
        int i => i,
        double d => (long)d,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) => p,
        _ => 0
    } : 0;

    public bool Bool(string field) => Fields.TryGetValue(field, out var v) && v is true;
}

public enum InboxDocumentOpKind { Create, Replace, Upsert, Delete }

/// <summary>One write in an atomic single-partition batch. <see cref="ETag"/> makes Replace/Delete conditional.</summary>
public sealed record InboxDocumentOp(InboxDocumentOpKind Kind, string Id, IReadOnlyDictionary<string, object?>? Fields = null, string? ETag = null)
{
    public static InboxDocumentOp Create(string id, IReadOnlyDictionary<string, object?> fields) => new(InboxDocumentOpKind.Create, id, fields);
    public static InboxDocumentOp Replace(string id, IReadOnlyDictionary<string, object?> fields, string? etag) => new(InboxDocumentOpKind.Replace, id, fields, etag);
    public static InboxDocumentOp Upsert(string id, IReadOnlyDictionary<string, object?> fields) => new(InboxDocumentOpKind.Upsert, id, fields);
    public static InboxDocumentOp Delete(string id, string? etag = null) => new(InboxDocumentOpKind.Delete, id, null, etag);
}

/// <summary>A field predicate. <see cref="Op"/> is <c>eq</c>, <c>lt</c>, <c>le</c>, <c>gt</c>, <c>ge</c>, or <c>in</c> (Value is <c>string[]</c>).</summary>
public sealed record InboxDocumentFilter(string Field, string Op, object Value)
{
    public bool Matches(IReadOnlyDictionary<string, object?> fields)
    {
        fields.TryGetValue(Field, out var actual);
        if (Op == "in") return actual is string s && ((string[])Value).Contains(s, StringComparer.Ordinal);
        var cmp = (actual, Value) switch
        {
            (string a, string b) => string.CompareOrdinal(a, b),
            (long a, long b) => a.CompareTo(b),
            (int a, long b) => ((long)a).CompareTo(b),
            (bool a, bool b) => a == b ? 0 : 1,
            _ => (int?)null
        };
        if (cmp is null) return false;
        return Op switch
        {
            "eq" => cmp == 0,
            "lt" => cmp < 0,
            "le" => cmp <= 0,
            "gt" => cmp > 0,
            "ge" => cmp >= 0,
            _ => throw new ArgumentOutOfRangeException(nameof(Op), Op, null)
        };
    }
}

/// <summary>
/// A query over one partition (<see cref="Pk"/>), a partition-key prefix (<see cref="PkPrefix"/>), or the whole store.
/// Single-partition results are ordered by id (ordinal); <see cref="Take"/> caps the result count.
/// </summary>
public sealed record InboxDocumentQuery(
    string? Pk = null,
    string? PkPrefix = null,
    string? IdFrom = null,
    string? IdTo = null,
    IReadOnlyList<InboxDocumentFilter>? Filters = null,
    int? Take = null);

/// <summary>
/// The partitioned, ETag-conditional document store a <see cref="DocumentInboxStore"/> runs on: Azure Table (entity group
/// transactions) and Cosmos DB (transactional batches) implement it.
/// </summary>
public interface IInboxDocumentStore
{
    Task<InboxDocument?> ReadAsync(string pk, string id, CancellationToken ct = default);
    Task<IReadOnlyList<InboxDocument>> QueryAsync(InboxDocumentQuery query, CancellationToken ct = default);
    /// <summary>Applies every op atomically within <paramref name="pk"/>; false when a precondition fails (exists, ETag, or missing).</summary>
    Task<bool> TryBatchAsync(string pk, IReadOnlyList<InboxDocumentOp> ops, CancellationToken ct = default);
}

/// <summary>
/// Process-local <see cref="IInboxDocumentStore"/> with the same ETag and batch semantics (tests and tooling). Like an
/// Azure Table entity, a document may hold at most <paramref name="maxDocumentBytes"/> bytes, strings counted as UTF-16.
/// </summary>
public sealed class InMemoryInboxDocumentStore(int maxDocumentBytes = InMemoryInboxDocumentStore.AzureTableEntityBytes) : IInboxDocumentStore
{
    public const int AzureTableEntityBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly SortedDictionary<(string Pk, string Id), (Dictionary<string, object?> Fields, string ETag)> _docs =
        new(Comparer<(string Pk, string Id)>.Create((a, b) =>
        {
            var c = string.CompareOrdinal(a.Pk, b.Pk);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        }));
    private long _etag;

    public int Count { get { lock (_gate) return _docs.Count; } }

    public Task<InboxDocument?> ReadAsync(string pk, string id, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_docs.TryGetValue((pk, id), out var d) ? new InboxDocument(pk, id, new Dictionary<string, object?>(d.Fields), d.ETag) : null);
    }

    public Task<IReadOnlyList<InboxDocument>> QueryAsync(InboxDocumentQuery q, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var result = _docs
                .Where(kv => (q.Pk is null || kv.Key.Pk == q.Pk)
                    && (q.PkPrefix is null || kv.Key.Pk.StartsWith(q.PkPrefix, StringComparison.Ordinal))
                    && (q.IdFrom is null || string.CompareOrdinal(kv.Key.Id, q.IdFrom) >= 0)
                    && (q.IdTo is null || string.CompareOrdinal(kv.Key.Id, q.IdTo) < 0)
                    && (q.Filters ?? []).All(f => f.Matches(kv.Value.Fields)))
                .Select(kv => new InboxDocument(kv.Key.Pk, kv.Key.Id, new Dictionary<string, object?>(kv.Value.Fields), kv.Value.ETag));
            if (q.Take is { } take) result = result.Take(take);
            return Task.FromResult<IReadOnlyList<InboxDocument>>(result.ToList());
        }
    }

    public Task<bool> TryBatchAsync(string pk, IReadOnlyList<InboxDocumentOp> ops, CancellationToken ct = default)
    {
        foreach (var op in ops)
        {
            var size = (op.Fields ?? new Dictionary<string, object?>()).Sum(kv => 2 * kv.Key.Length + (kv.Value is string s ? 2 * s.Length : 8));
            if (size > maxDocumentBytes)
                throw new InvalidOperationException($"Document '{op.Id}' is {size} bytes; the store allows {maxDocumentBytes}.");
        }
        lock (_gate)
        {
            foreach (var op in ops)
            {
                var exists = _docs.TryGetValue((pk, op.Id), out var cur);
                var ok = op.Kind switch
                {
                    InboxDocumentOpKind.Create => !exists,
                    InboxDocumentOpKind.Replace or InboxDocumentOpKind.Delete => exists && (op.ETag is null || op.ETag == cur.ETag),
                    _ => true
                };
                if (!ok) return Task.FromResult(false);
            }
            foreach (var op in ops)
            {
                if (op.Kind == InboxDocumentOpKind.Delete) _docs.Remove((pk, op.Id));
                else _docs[(pk, op.Id)] = (new Dictionary<string, object?>(op.Fields!), $"\"{++_etag}\"");
            }
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// Durable multi-writer inbox on a partitioned document store (`[actors] backend = "azure_table"` or `"cosmos"`), shared
/// by .NET and Python replicas. Layout (<c>docs/persistence.md</c>, "Azure Table and Cosmos DB inbox layout"): every lane's
/// lane document, slots, and entries live in one of <see cref="ShardCount"/> shard partitions per scope, so admission,
/// claims, and every fenced transition are one ETag-conditional batch; the lane documents of a shard are its ready index.
/// Envelope, receipt, output, and secret documents live in their own partitions. Lane depth is exact; scope depth is the
/// sum of lane depths, cached for one second plus local admits (soft). Cross-pod wakeup is a one-second claim poll.
/// </summary>
public sealed class DocumentInboxStore : IInboxStore
{
    public const int ShardCount = 16;
    private const int MaxAttempts = 64;
    private static readonly TimeSpan StaleReservation = TimeSpan.FromMinutes(5);
    private static readonly string[] OpenStatuses = [InboxStatus.Queued, InboxStatus.Leased];

    private readonly IInboxDocumentStore _docs;
    private readonly TimeProvider _time;
    private readonly List<Action<string>> _listeners = [];
    private readonly Dictionary<string, (long Count, DateTimeOffset At)> _scopeDepth = new(StringComparer.Ordinal);

    public string Capabilities { get; }
    public TimeSpan SafetyReconcileInterval => TimeSpan.FromSeconds(1);

    public DocumentInboxStore(IInboxDocumentStore docs, string capabilities = "durable;multi-writer;poll-wakeup;fifo:strict", TimeProvider? timeProvider = null)
    {
        _docs = docs;
        Capabilities = capabilities;
        _time = timeProvider ?? TimeProvider.System;
    }

    // ---- layout (identical in autoorg_core.inbox_stores.DocumentInboxStore) ----

    public static string Hash(string s) => InboxEntryCodec.Sha256Hex(s)[..32];
    public static int ShardOf(string laneKey) => Convert.ToInt32(InboxEntryCodec.Sha256Hex(laneKey)[..1], 16);
    public static string ScopePrefix(string scope) => Hash(scope) + "|";
    public static string ShardPk(string scope, int shard) => $"{Hash(scope)}|s{shard.ToString("D2", CultureInfo.InvariantCulture)}";
    public static string LanePk(string scope, string laneKey) => ShardPk(scope, ShardOf(laneKey));
    public static string EnvelopePk(string scope, string envelopeId) => $"{Hash(scope)}|e|{Hash(envelopeId)}";
    public static string ReceiptPk(string scope, string receiptSha256) => $"{Hash(scope)}|r|{Hash(receiptSha256)}";
    public static string OutputPk(string scope, string correlationId) => $"{Hash(scope)}|o|{Hash(correlationId)}";
    public static string SecretPk(string scope) => $"{Hash(scope)}|k";
    public static string LaneId(string laneKey) => "l:" + Hash(laneKey);
    /// <summary>Slot ids sort by descending sequence number, so a lane's highest sequence is its first slot.</summary>
    public static string SlotId(string laneKey, long seq) => $"q:{Hash(laneKey)}:{(long.MaxValue - seq).ToString("D19", CultureInfo.InvariantCulture)}";
    public static string EntryId(string envelopeId) => "e:" + Hash(envelopeId);
    public static string OutputId(string envelopeId) => "o:" + Hash(envelopeId);
    /// <summary>Partition of an envelope's out-of-line payload chunks (<see cref="PayloadChunkId"/>).</summary>
    public static string PayloadPk(string scope, string envelopeId) => $"{Hash(scope)}|p|{Hash(envelopeId)}";
    /// <summary>Partition of an output's out-of-line payload chunks (same chunk layout as <see cref="PayloadPk"/>).</summary>
    public static string OutputPayloadPk(string scope, string envelopeId) => $"{Hash(scope)}|op|{Hash(envelopeId)}";
    /// <summary>Content-addressed, so a retried or duplicate admission rewrites the same chunks.</summary>
    public static string PayloadChunkId(string payloadHash, int index) => $"p:{payloadHash}:{index.ToString("D4", CultureInfo.InvariantCulture)}";
    /// <summary>Payload JSON longer than this many UTF-16 code units is stored out of the lane batch, in payload chunks.</summary>
    public const int InlinePayloadMax = 32_768;
    /// <summary>UTF-16 code units per payload chunk: 256 KiB in an Azure Table entity, under 1 MB as escaped Cosmos JSON.</summary>
    public const int PayloadChunkChars = 131_072;
    private static readonly TimeSpan OrphanPayloadAge = TimeSpan.FromHours(1);
    private const string EnvelopeIndexId = "env";
    private const string ReceiptIndexId = "rcpt";
    private const string SecretId = "secret";

    /// <summary>Splits <paramref name="s"/> into pieces of at most <paramref name="maxUnits"/> UTF-16 code units, never inside a surrogate pair.</summary>
    public static List<string> SplitUtf16(string s, int maxUnits)
    {
        var parts = new List<string>();
        for (var i = 0; i < s.Length;)
        {
            var n = Math.Min(maxUnits, s.Length - i);
            if (i + n < s.Length && char.IsHighSurrogate(s[i + n - 1])) n--;
            parts.Add(s.Substring(i, n));
            i += n;
        }
        return parts;
    }

    private static string Next(string prefix) => prefix[..^1] + (char)(prefix[^1] + 1);

    private sealed record LaneDoc(string Scope, string Key, long Head, long Tail, long Epoch, bool Blocked, string ClaimedBy,
        long ClaimedUntilMs, long ReadyAtMs, string HeadId, string? ETag)
    {
        public long Depth => Head <= Tail ? Tail - Head + 1 : 0;
        public bool ClaimLive(long now) => ClaimedBy.Length > 0 && ClaimedUntilMs > now;
        public bool Claimable(long now) => !Blocked && Head <= Tail && HeadId.Length > 0 && ReadyAtMs > 0 && ReadyAtMs <= now && !ClaimLive(now);

        public Dictionary<string, object?> Fields() => new()
        {
            ["kind"] = "lane", ["scope"] = Scope, ["laneKey"] = Key, ["head"] = Head, ["tail"] = Tail, ["epoch"] = Epoch,
            ["blocked"] = Blocked, ["claimedBy"] = ClaimedBy, ["claimedUntilMs"] = ClaimedUntilMs, ["readyAtMs"] = ReadyAtMs, ["headId"] = HeadId
        };

        public LaneDoc Unclaimed() => this with { ClaimedBy = "", ClaimedUntilMs = 0 };

        public static LaneDoc From(InboxDocument d) => new(d.Str("scope"), d.Str("laneKey"), d.Long("head"), d.Long("tail"), d.Long("epoch"),
            d.Bool("blocked"), d.Str("claimedBy"), d.Long("claimedUntilMs"), d.Long("readyAtMs"), d.Str("headId"), d.ETag);
    }

    private static long Ms(DateTimeOffset? t) => t is { } v ? v.ToUnixTimeMilliseconds() : 0;

    private static readonly IReadOnlyDictionary<string, object?> NoPayload = new Dictionary<string, object?>(StringComparer.Ordinal);

    private sealed record OutOfLinePayload(string Hash, List<string> Chunks);

    /// <summary>The payload's chunks when its JSON is too long to stay in its entry or output document; null when it stays inline.</summary>
    private static OutOfLinePayload? OutOfLine(IReadOnlyDictionary<string, object?> payload)
    {
        var json = InboxEntryCodec.SerializePayload(payload);
        return json.Length > InlinePayloadMax ? new(Hash(json), SplitUtf16(json, PayloadChunkChars)) : null;
    }

    private static OutOfLinePayload? OutOfLine(InboxEntry e) => OutOfLine(e.Envelope.Payload);

    /// <summary>An out-of-line payload leaves <c>envelope.payload</c> empty in <c>json</c> and names its chunks in <c>payloadHash</c>/<c>payloadChunks</c>.</summary>
    private static Dictionary<string, object?> EntryFields(InboxEntry e)
    {
        var payload = OutOfLine(e);
        return new()
        {
            ["kind"] = "entry", ["scope"] = e.Scope, ["envelopeId"] = e.EnvelopeId, ["laneKey"] = e.LaneKey, ["laneSeq"] = e.LaneSeq,
            ["correlationId"] = e.Envelope.CorrelationId, ["target"] = e.Envelope.Target, ["status"] = e.Status,
            ["receiptSha256"] = e.ReceiptIdSha256, ["bodySha256"] = e.Admission.BodySha256, ["admittedAtMs"] = Ms(e.Admission.AdmittedAtUtc),
            ["handedOffAtMs"] = Ms(e.HandedOffAtUtc), ["expiresAtMs"] = Ms(e.ExpiresAtUtc),
            ["payloadHash"] = payload?.Hash ?? "", ["payloadChunks"] = (long)(payload?.Chunks.Count ?? 0),
            ["json"] = InboxEntryCodec.Serialize(payload is null ? e : e with { Envelope = e.Envelope with { Payload = NoPayload } })
        };
    }

    /// <summary>
    /// Writes an out-of-line payload's chunks (idempotent upserts) before the document that names them. <paramref name="owner"/>
    /// identifies that document: an entry by scope and envelope id, an output also by correlation id and <c>output = true</c>.
    /// </summary>
    private async Task WriteChunksAsync(string pk, OutOfLinePayload payload, IReadOnlyDictionary<string, object?> owner, CancellationToken ct)
    {
        for (var i = 0; i < payload.Chunks.Count; i++)
        {
            var fields = new Dictionary<string, object?>(owner)
            {
                ["kind"] = "payload", ["payloadHash"] = payload.Hash, ["index"] = (long)i, ["createdAtMs"] = NowMs, ["data"] = payload.Chunks[i]
            };
            await _docs.TryBatchAsync(pk, [InboxDocumentOp.Upsert(PayloadChunkId(payload.Hash, i), fields)], ct).ConfigureAwait(false);
        }
    }

    /// <summary>Writes an out-of-line payload's chunks before the admission reserves its envelope id.</summary>
    private Task WritePayloadAsync(InboxEntry e, CancellationToken ct)
        => OutOfLine(e) is { } payload
            ? WriteChunksAsync(PayloadPk(e.Scope, e.EnvelopeId), payload, new Dictionary<string, object?> { ["scope"] = e.Scope, ["envelopeId"] = e.EnvelopeId }, ct)
            : Task.CompletedTask;

    private async Task DropChunksAsync(string pk, string payloadHash, CancellationToken ct)
    {
        if (payloadHash.Length == 0) return;
        var prefix = $"p:{payloadHash}:";
        foreach (var d in await _docs.QueryAsync(new InboxDocumentQuery(Pk: pk, IdFrom: prefix, IdTo: Next(prefix)), ct).ConfigureAwait(false))
            await _docs.TryBatchAsync(d.Pk, [InboxDocumentOp.Delete(d.Id, d.ETag)], ct).ConfigureAwait(false);
    }

    private Task DropPayloadAsync(string scope, string envelopeId, string payloadHash, CancellationToken ct)
        => DropChunksAsync(PayloadPk(scope, envelopeId), payloadHash, ct);

    /// <summary>The JSON of an out-of-line payload, checked against its hash and chunk count.</summary>
    private async Task<string> ReadChunksAsync(string pk, string payloadHash, long count, string owner, CancellationToken ct)
    {
        var prefix = $"p:{payloadHash}:";
        var chunks = await _docs.QueryAsync(new InboxDocumentQuery(Pk: pk, IdFrom: prefix, IdTo: Next(prefix)), ct).ConfigureAwait(false);
        var json = string.Concat(chunks.Select(c => c.Str("data")));
        if (chunks.Count != count || Hash(json) != payloadHash)
            throw new InvalidDataException($"Inbox {owner} has {chunks.Count} of {count} payload chunks.");
        return json;
    }

    /// <summary>Whether a payload chunk still belongs to its envelope's stored entry or output.</summary>
    private async Task<bool> PayloadReferencedAsync(InboxDocument chunk, CancellationToken ct)
    {
        var (scope, envelopeId) = (chunk.Str("scope"), chunk.Str("envelopeId"));
        if (chunk.Bool("output"))
        {
            var output = await _docs.ReadAsync(OutputPk(scope, chunk.Str("correlationId")), OutputId(envelopeId), ct).ConfigureAwait(false);
            return output is not null && output.Str("payloadHash") == chunk.Str("payloadHash");
        }
        var index = await _docs.ReadAsync(EnvelopePk(scope, envelopeId), EnvelopeIndexId, ct).ConfigureAwait(false);
        if (index is null) return false;
        var entry = await _docs.ReadAsync(LanePk(scope, index.Str("laneKey")), EntryId(envelopeId), ct).ConfigureAwait(false);
        return entry is not null && entry.Str("payloadHash") == chunk.Str("payloadHash");
    }

    private static Dictionary<string, object?> SlotFields(InboxEntry e) => new()
    {
        ["kind"] = "slot", ["scope"] = e.Scope, ["laneKey"] = e.LaneKey, ["seq"] = e.LaneSeq, ["envelopeId"] = e.EnvelopeId,
        ["open"] = e.Status == InboxStatus.Queued || e.Status == InboxStatus.Leased
    };

    /// <summary><paramref name="owner"/> names the admission call that wrote the index, the only one that may drop it again.</summary>
    private Dictionary<string, object?> IndexFields(InboxEntry e, string owner) => new()
    {
        ["kind"] = "env", ["scope"] = e.Scope, ["envelopeId"] = e.EnvelopeId, ["laneKey"] = e.LaneKey,
        ["bodySha256"] = e.Admission.BodySha256, ["receiptSha256"] = e.ReceiptIdSha256, ["createdAtMs"] = NowMs, ["owner"] = owner
    };

    private static Dictionary<string, object?> ReceiptFields(InboxEntry e, string owner) => new()
    {
        ["kind"] = "rcpt", ["scope"] = e.Scope, ["envelopeId"] = e.EnvelopeId, ["laneKey"] = e.LaneKey, ["receiptSha256"] = e.ReceiptIdSha256,
        ["owner"] = owner
    };

    private DateTimeOffset Now => InboxEntryCodec.Truncate(_time.GetUtcNow());
    private long NowMs => Now.ToUnixTimeMilliseconds();

    /// <summary>The entry a document holds, with its out-of-line payload read back and checked against its hash.</summary>
    private async Task<InboxEntry> LoadAsync(InboxDocument d, CancellationToken ct)
    {
        var e = InboxEntryCodec.Parse(d.Str("json"));
        var count = d.Long("payloadChunks");
        if (count == 0) return e;
        var json = await ReadChunksAsync(PayloadPk(e.Scope, e.EnvelopeId), d.Str("payloadHash"), count, $"entry '{e.EnvelopeId}'", ct).ConfigureAwait(false);
        return e with { Envelope = e.Envelope with { Payload = InboxEntryCodec.ParsePayload(json) } };
    }

    private async Task<InboxEntry?> LoadAsync(InboxDocument? d, string scope, string envelopeId, CancellationToken ct)
    {
        if (d is null) return null;
        var e = await LoadAsync(d, ct).ConfigureAwait(false);
        return e.Scope == scope && e.EnvelopeId == envelopeId ? e : null;
    }

    private async Task<LaneDoc?> ReadLaneAsync(string scope, string laneKey, CancellationToken ct)
    {
        var d = await _docs.ReadAsync(LanePk(scope, laneKey), LaneId(laneKey), ct).ConfigureAwait(false);
        return d is null ? null : LaneDoc.From(d) is { } lane && lane.Scope == scope && lane.Key == laneKey ? lane : null;
    }

    private async Task<(InboxEntry? Entry, string? ETag)> ReadEntryAsync(string scope, string laneKey, string envelopeId, CancellationToken ct)
    {
        var d = await _docs.ReadAsync(LanePk(scope, laneKey), EntryId(envelopeId), ct).ConfigureAwait(false);
        return (await LoadAsync(d, scope, envelopeId, ct).ConfigureAwait(false), d?.ETag);
    }

    /// <summary>The entry an envelope id resolves to, through its envelope index document.</summary>
    private async Task<(InboxEntry? Entry, string? ETag, InboxDocument? Index)> FindAsync(string scope, string envelopeId, CancellationToken ct)
    {
        var index = await _docs.ReadAsync(EnvelopePk(scope, envelopeId), EnvelopeIndexId, ct).ConfigureAwait(false);
        if (index is null || index.Str("scope") != scope || index.Str("envelopeId") != envelopeId) return (null, null, null);
        var (entry, etag) = await ReadEntryAsync(scope, index.Str("laneKey"), envelopeId, ct).ConfigureAwait(false);
        return (entry, etag, index);
    }

    /// <summary>Highest sequence number any retained slot of the lane still uses (0 when none), so a recreated lane never reuses one.</summary>
    private async Task<long> MaxSeqAsync(string scope, string laneKey, CancellationToken ct)
    {
        var prefix = $"q:{Hash(laneKey)}:";
        var first = await _docs.QueryAsync(new InboxDocumentQuery(Pk: LanePk(scope, laneKey), IdFrom: prefix, IdTo: Next(prefix), Take: 1), ct).ConfigureAwait(false);
        return first.Count == 0 ? 0 : first[0].Long("seq");
    }

    /// <summary>The lane after its head at <paramref name="fromSeq"/> passed: the next open slot becomes the head, or the lane is empty (null = delete it).</summary>
    private async Task<LaneDoc?> AdvancedAsync(LaneDoc lane, long fromSeq, CancellationToken ct)
    {
        LaneDoc? next = null;
        if (lane.Tail > fromSeq)
        {
            var slots = await _docs.QueryAsync(new InboxDocumentQuery(Pk: LanePk(lane.Scope, lane.Key), IdFrom: SlotId(lane.Key, lane.Tail),
                IdTo: SlotId(lane.Key, fromSeq), Filters: [new("open", "eq", true)]), ct).ConfigureAwait(false);
            if (slots.Count > 0)
            {
                var slot = slots[^1];
                next = lane.Unclaimed() with { Head = slot.Long("seq"), HeadId = slot.Str("envelopeId"), ReadyAtMs = NowMs, Blocked = false };
            }
        }
        return next;
    }

    private async Task<long> ScopeDepthAsync(string scope, CancellationToken ct, bool exact = false)
    {
        if (!exact)
            lock (_scopeDepth)
                if (_scopeDepth.TryGetValue(scope, out var cached) && _time.GetUtcNow() - cached.At < TimeSpan.FromSeconds(1))
                    return cached.Count;
        var lanes = await AllLanesAsync(scope, ct).ConfigureAwait(false);
        var count = lanes.Sum(l => l.Depth);
        lock (_scopeDepth) _scopeDepth[scope] = (count, _time.GetUtcNow());
        return count;
    }

    private void CountLocalAdmit(string scope)
    {
        lock (_scopeDepth)
            if (_scopeDepth.TryGetValue(scope, out var cached))
                _scopeDepth[scope] = (cached.Count + 1, cached.At);
    }

    private async Task<List<InboxDocument>> PerShardAsync(string scope, Func<int, InboxDocumentQuery> query, CancellationToken ct)
    {
        var parts = await Task.WhenAll(Enumerable.Range(0, ShardCount).Select(s => _docs.QueryAsync(query(s), ct))).ConfigureAwait(false);
        return parts.SelectMany(p => p).Where(d => d.Str("scope") == scope).ToList();
    }

    private async Task<List<LaneDoc>> AllLanesAsync(string scope, CancellationToken ct, params InboxDocumentFilter[] filters)
        => (await PerShardAsync(scope, s => new InboxDocumentQuery(Pk: ShardPk(scope, s), IdFrom: "l:", IdTo: "l;", Filters: filters), ct).ConfigureAwait(false))
            .Select(LaneDoc.From).ToList();

    private Task<List<InboxDocument>> EntriesAsync(string scope, CancellationToken ct, params InboxDocumentFilter[] filters)
        => PerShardAsync(scope, s => new InboxDocumentQuery(Pk: ShardPk(scope, s), IdFrom: "e:", IdTo: "e;", Filters: filters), ct);

    private static InvalidOperationException Contended(string what) => new($"Inbox {what} kept conflicting with concurrent writers; retry.");

    public async Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
    {
        if (limits.ExactDepth)
            throw new NotSupportedException(
                "[ingress].exact_depth = true is not supported on partitioned document inbox stores (azure_table, cosmos); " +
                "use postgres, sqlite, json_dir, or in_memory for atomic exact scope quotas.");
        var scope = entry.Scope;
        var envPk = EnvelopePk(scope, entry.EnvelopeId);
        var pk = LanePk(scope, entry.LaneKey);
        var owner = Guid.NewGuid().ToString("N");
        var payloadWritten = false;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var index = await _docs.ReadAsync(envPk, EnvelopeIndexId, ct).ConfigureAwait(false);
            if (index is not null)
            {
                var (existing, _) = await ReadEntryAsync(scope, index.Str("laneKey"), entry.EnvelopeId, ct).ConfigureAwait(false);
                if (existing is not null)
                {
                    var decision = existing.Admission.BodySha256 == entry.Admission.BodySha256 ? InboxAdmitDecision.Duplicate : InboxAdmitDecision.Conflict;
                    var existingLane = await ReadLaneAsync(scope, existing.LaneKey, ct).ConfigureAwait(false);
                    return new InboxAdmitResult(decision, existing,
                        InboxStatus.IsOpen(existing.Status) && existingLane is not null ? existing.LaneSeq - existingLane.Head : -1,
                        existingLane?.Depth ?? 0, await ScopeDepthAsync(scope, ct).ConfigureAwait(false));
                }
                // A reservation without an entry: an admission in flight, or one that crashed before its lane write.
                if ((index.Str("bodySha256") != entry.Admission.BodySha256 || index.Str("laneKey") != entry.LaneKey)
                    && NowMs - index.Long("createdAtMs") < StaleReservation.TotalMilliseconds)
                    return new InboxAdmitResult(InboxAdmitDecision.Conflict, null, -1, 0, await ScopeDepthAsync(scope, ct).ConfigureAwait(false));
            }

            var lane = await ReadLaneAsync(scope, entry.LaneKey, ct).ConfigureAwait(false);
            var laneDepth = lane?.Depth ?? 0;
            var scopeDepth = await ScopeDepthAsync(scope, ct, limits.ExactDepth).ConfigureAwait(false);
            if (laneDepth >= limits.MaxLaneDepth || scopeDepth >= limits.MaxDepth)
            {
                if (index is not null && index.Str("owner") == owner) await DropOwnedIndexesAsync(entry, index, owner, ct).ConfigureAwait(false);
                return new InboxAdmitResult(laneDepth >= limits.MaxLaneDepth ? InboxAdmitDecision.LaneFull : InboxAdmitDecision.ScopeFull,
                    null, -1, laneDepth, scopeDepth);
            }
            if (!payloadWritten)
            {
                await WritePayloadAsync(entry, ct).ConfigureAwait(false);
                payloadWritten = true;
            }
            // Reserve the envelope id under this call's owner token: create it, or take over a crashed, stale, or
            // concurrent same-body reservation, so a capacity rejection elsewhere never drops an index this admission uses.
            if (index is null
                    ? !await _docs.TryBatchAsync(envPk, [InboxDocumentOp.Create(EnvelopeIndexId, IndexFields(entry, owner))], ct).ConfigureAwait(false)
                    : index.Str("owner") != owner
                      && !await _docs.TryBatchAsync(envPk, [InboxDocumentOp.Replace(EnvelopeIndexId, IndexFields(entry, owner), index.ETag)], ct).ConfigureAwait(false))
                continue;
            await _docs.TryBatchAsync(ReceiptPk(scope, entry.ReceiptIdSha256), [InboxDocumentOp.Upsert(ReceiptIndexId, ReceiptFields(entry, owner))], ct).ConfigureAwait(false);

            var tail = lane?.Tail ?? await MaxSeqAsync(scope, entry.LaneKey, ct).ConfigureAwait(false);
            var current = lane ?? new LaneDoc(scope, entry.LaneKey, tail + 1, tail, 0, false, "", 0, 0, "", null);
            var seq = tail + 1;
            var stored = entry with { LaneSeq = seq, Status = InboxStatus.Queued, Attempts = 0 };
            var updated = current.Head > current.Tail
                ? current with { Head = seq, Tail = seq, HeadId = entry.EnvelopeId, ReadyAtMs = current.Blocked ? 0 : NowMs }
                : current with { Tail = seq };
            var ok = await _docs.TryBatchAsync(pk,
            [
                lane is null ? InboxDocumentOp.Create(LaneId(entry.LaneKey), updated.Fields()) : InboxDocumentOp.Replace(LaneId(entry.LaneKey), updated.Fields(), lane.ETag),
                InboxDocumentOp.Create(EntryId(entry.EnvelopeId), EntryFields(stored)),
                InboxDocumentOp.Create(SlotId(entry.LaneKey, seq), SlotFields(stored))
            ], ct).ConfigureAwait(false);
            if (!ok) continue;
            CountLocalAdmit(scope);
            Notify(scope);
            return new InboxAdmitResult(InboxAdmitDecision.Admitted, stored, seq - updated.Head, updated.Depth, scopeDepth + 1);
        }
        throw Contended("admission");
    }

    /// <summary>
    /// Drops the reservation this admission call made, ETag-conditionally and receipt first, so an index another admission
    /// of the same envelope id has since taken over (and may commit against) is left alone.
    /// </summary>
    private async Task DropOwnedIndexesAsync(InboxEntry entry, InboxDocument index, string owner, CancellationToken ct)
    {
        var rcptPk = ReceiptPk(entry.Scope, entry.ReceiptIdSha256);
        if (await _docs.ReadAsync(rcptPk, ReceiptIndexId, ct).ConfigureAwait(false) is { } rcpt && rcpt.Str("owner") == owner)
            await _docs.TryBatchAsync(rcptPk, [InboxDocumentOp.Delete(ReceiptIndexId, rcpt.ETag)], ct).ConfigureAwait(false);
        await _docs.TryBatchAsync(EnvelopePk(entry.Scope, entry.EnvelopeId), [InboxDocumentOp.Delete(EnvelopeIndexId, index.ETag)], ct).ConfigureAwait(false);
    }

    /// <summary>The envelope and receipt index documents of an entry, read while the entry still exists (so before anyone can take them over).</summary>
    private async Task<(InboxDocument? Env, InboxDocument? Rcpt)> IndexesAsync(string scope, string envelopeId, string receiptSha256, CancellationToken ct)
    {
        var env = await _docs.ReadAsync(EnvelopePk(scope, envelopeId), EnvelopeIndexId, ct).ConfigureAwait(false);
        var rcpt = await _docs.ReadAsync(ReceiptPk(scope, receiptSha256), ReceiptIndexId, ct).ConfigureAwait(false);
        return (env is not null && env.Str("scope") == scope && env.Str("envelopeId") == envelopeId ? env : null,
            rcpt is not null && rcpt.Str("scope") == scope && rcpt.Str("envelopeId") == envelopeId ? rcpt : null);
    }

    /// <summary>
    /// Drops the indexes of a deleted entry only at the versions read before the delete: a same-id admission that took the
    /// entryless reservation over in between rewrote them, and keeps them.
    /// </summary>
    private async Task DropIndexesAsync((InboxDocument? Env, InboxDocument? Rcpt) indexes, CancellationToken ct)
    {
        if (indexes.Env is { } env)
            await _docs.TryBatchAsync(env.Pk, [InboxDocumentOp.Delete(EnvelopeIndexId, env.ETag)], ct).ConfigureAwait(false);
        if (indexes.Rcpt is { } rcpt)
            await _docs.TryBatchAsync(rcpt.Pk, [InboxDocumentOp.Delete(ReceiptIndexId, rcpt.ETag)], ct).ConfigureAwait(false);
    }

    private async Task<InboxClaim?> TryClaimAsync(LaneDoc? lane, string owner, TimeSpan lease, IReadOnlyCollection<string>? excluded, CancellationToken ct)
    {
        for (var attempt = 0; lane is not null && attempt < 8; attempt++)
        {
            var now = NowMs;
            if (!lane.Claimable(now)) return null;
            var (head, etag) = await ReadEntryAsync(lane.Scope, lane.Key, lane.HeadId, ct).ConfigureAwait(false);
            if (head is null || !InboxStatus.IsOpen(head.Status) || head.LaneSeq != lane.Head || Ms(head.NextAttemptAtUtc) > now
                || (excluded is not null && excluded.Contains(head.Envelope.Target)))
                return null;
            var claimed = lane with { Epoch = lane.Epoch + 1, ClaimedBy = owner, ClaimedUntilMs = now + (long)lease.TotalMilliseconds };
            var leased = head with { Status = InboxStatus.Leased, Attempts = head.Attempts + 1, NextAttemptAtUtc = null };
            if (await _docs.TryBatchAsync(LanePk(lane.Scope, lane.Key),
                [InboxDocumentOp.Replace(LaneId(lane.Key), claimed.Fields(), lane.ETag), InboxDocumentOp.Replace(EntryId(head.EnvelopeId), EntryFields(leased), etag)], ct).ConfigureAwait(false))
                return new InboxClaim(lane.Scope, lane.Key, lane.Head, owner, claimed.Epoch, leased);
            lane = await ReadLaneAsync(lane.Scope, lane.Key, ct).ConfigureAwait(false);
        }
        return null;
    }

    public async Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
    {
        if (max <= 0) return [];
        var now = NowMs;
        var ready = (await AllLanesAsync(scope, ct, new("readyAtMs", "gt", 0L), new("readyAtMs", "le", now), new("claimedUntilMs", "le", now)).ConfigureAwait(false))
            .Where(l => l.Claimable(now))
            .OrderBy(l => l.ReadyAtMs).ThenBy(l => l.Key, StringComparer.Ordinal)
            .ToList();
        var claims = new List<InboxClaim>();
        foreach (var lane in ready)
        {
            if (claims.Count >= max) break;
            if (await TryClaimAsync(lane, owner, lease, excludedTargets, ct).ConfigureAwait(false) is { } claim) claims.Add(claim);
        }
        return claims;
    }

    public async Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
        => await TryClaimAsync(await ReadLaneAsync(scope, laneKey, ct).ConfigureAwait(false), owner, lease, null, ct).ConfigureAwait(false);

    /// <summary>The lane and its head entry while <paramref name="claim"/> still holds them; null once fenced out.</summary>
    private async Task<(LaneDoc Lane, InboxEntry Head, string? ETag)?> HeldAsync(InboxClaim claim, CancellationToken ct)
    {
        var lane = await ReadLaneAsync(claim.Scope, claim.LaneKey, ct).ConfigureAwait(false);
        if (lane is null || lane.ClaimedBy != claim.Owner || lane.Epoch != claim.Epoch || lane.Head != claim.Seq) return null;
        var (head, etag) = await ReadEntryAsync(claim.Scope, claim.LaneKey, claim.Entry.EnvelopeId, ct).ConfigureAwait(false);
        return head is not null && head.LaneSeq == claim.Seq && head.Status == InboxStatus.Leased ? (lane, head, etag) : null;
    }

    public async Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await HeldAsync(claim, ct).ConfigureAwait(false) is not { } held) return false;
            var renewed = held.Lane with { ClaimedUntilMs = NowMs + (long)lease.TotalMilliseconds };
            if (await _docs.TryBatchAsync(LanePk(claim.Scope, claim.LaneKey), [InboxDocumentOp.Replace(LaneId(claim.LaneKey), renewed.Fields(), held.Lane.ETag)], ct).ConfigureAwait(false))
                return true;
        }
        throw Contended("lease renewal");
    }

    /// <summary>The ops that write <paramref name="lane"/> (or delete it once empty, unblocked, and unclaimed).</summary>
    private static InboxDocumentOp LaneOp(LaneDoc original, LaneDoc? updated)
        => updated is null || (updated.Head > updated.Tail && !updated.Blocked && updated.ClaimedBy.Length == 0)
            ? InboxDocumentOp.Delete(LaneId(original.Key), original.ETag)
            : InboxDocumentOp.Replace(LaneId(original.Key), updated.Fields(), original.ETag);

    private LaneDoc Emptied(LaneDoc lane) => lane.Unclaimed() with { Head = lane.Tail + 1, HeadId = "", ReadyAtMs = 0, Blocked = false };

    public async Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await HeldAsync(claim, ct).ConfigureAwait(false) is not { } held) return false;
            var (lane, head, etag) = held;
            var now = Now;
            InboxEntry updated;
            LaneDoc? next;
            switch (transition)
            {
                case InboxTransition.HandOff h:
                    updated = head with { Status = InboxStatus.HandedOff, Outcome = h.Outcome, ExecutedPod = h.ExecutedPod, HandedOffAtUtc = now, LastError = null };
                    next = await AdvancedAsync(lane, claim.Seq, ct).ConfigureAwait(false) ?? Emptied(lane);
                    break;
                case InboxTransition.Complete c:
                    updated = head with { Status = InboxStatus.Completed, Outcome = c.Outcome, ExecutedPod = c.ExecutedPod, HandedOffAtUtc = now,
                        CompletedAtUtc = now, ExpiresAtUtc = now + c.Retention, LastError = null };
                    next = await AdvancedAsync(lane, claim.Seq, ct).ConfigureAwait(false) ?? Emptied(lane);
                    break;
                case InboxTransition.Fail f:
                    updated = head with { Status = InboxStatus.Failed, Outcome = f.Outcome, OutputsComplete = f.OutputsComplete, LastError = f.Error, CompletedAtUtc = now, ExpiresAtUtc = now + f.Retention };
                    next = await AdvancedAsync(lane, claim.Seq, ct).ConfigureAwait(false) ?? Emptied(lane);
                    break;
                case InboxTransition.Retry r:
                    var at = InboxEntryCodec.Truncate(r.NextAttemptAtUtc);
                    updated = head with { Status = InboxStatus.Queued, NextAttemptAtUtc = at, LastError = r.Error };
                    next = lane.Unclaimed() with { ReadyAtMs = Math.Max(1, at.ToUnixTimeMilliseconds()) };
                    break;
                case InboxTransition.Dead d:
                    updated = head with { Status = InboxStatus.Dead, Outcome = InboxOutcome.InternalError, LastError = d.Error, CompletedAtUtc = now, ExpiresAtUtc = now + d.Retention };
                    next = d.BlockLane
                        ? lane.Unclaimed() with { Blocked = true, ReadyAtMs = 0 }
                        : await AdvancedAsync(lane, claim.Seq, ct).ConfigureAwait(false) ?? Emptied(lane);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(transition));
            }
            var ops = new List<InboxDocumentOp> { InboxDocumentOp.Replace(EntryId(head.EnvelopeId), EntryFields(updated), etag), LaneOp(lane, next) };
            if (!InboxStatus.IsOpen(updated.Status)) ops.Add(InboxDocumentOp.Upsert(SlotId(head.LaneKey, head.LaneSeq), SlotFields(updated)));
            if (await _docs.TryBatchAsync(LanePk(claim.Scope, claim.LaneKey), ops, ct).ConfigureAwait(false))
            {
                Notify(claim.Scope);
                return true;
            }
        }
        throw Contended("transition");
    }

    public async Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await HeldAsync(claim, ct).ConfigureAwait(false) is not { } held) return;
            var released = held.Lane.Unclaimed() with { ReadyAtMs = NowMs };
            if (await _docs.TryBatchAsync(LanePk(claim.Scope, claim.LaneKey),
                [InboxDocumentOp.Replace(LaneId(claim.LaneKey), released.Fields(), held.Lane.ETag),
                 InboxDocumentOp.Replace(EntryId(held.Head.EnvelopeId), EntryFields(held.Head with { Status = InboxStatus.Queued }), held.ETag)], ct).ConfigureAwait(false))
            {
                Notify(claim.Scope);
                return;
            }
        }
        throw Contended("release");
    }

    public async Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (e, etag, _) = await FindAsync(scope, envelopeId, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.HandedOff) return false;
            var now = Now;
            var done = e with { Status = InboxStatus.Completed, OutputsComplete = outputsComplete, NextAttemptAtUtc = null, CompletedAtUtc = now, ExpiresAtUtc = now + retention };
            if (await _docs.TryBatchAsync(LanePk(scope, e.LaneKey), [InboxDocumentOp.Replace(EntryId(envelopeId), EntryFields(done), etag)], ct).ConfigureAwait(false))
                return true;
        }
        throw Contended("completion");
    }

    public async Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (e, etag, _) = await FindAsync(scope, envelopeId, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.HandedOff) return false;
            var renewed = e with { NextAttemptAtUtc = Now + lease };
            if (await _docs.TryBatchAsync(LanePk(scope, e.LaneKey), [InboxDocumentOp.Replace(EntryId(envelopeId), EntryFields(renewed), etag)], ct).ConfigureAwait(false))
                return true;
        }
        throw Contended("handoff renewal");
    }

    public async Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default)
        => (await FindAsync(scope, envelopeId, ct).ConfigureAwait(false)).Entry;

    public async Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default)
    {
        var index = await _docs.ReadAsync(ReceiptPk(scope, receiptIdSha256), ReceiptIndexId, ct).ConfigureAwait(false);
        if (index is null || index.Str("scope") != scope || index.Str("receiptSha256") != receiptIdSha256) return null;
        var (e, _) = await ReadEntryAsync(scope, index.Str("laneKey"), index.Str("envelopeId"), ct).ConfigureAwait(false);
        return e is not null && e.ReceiptIdSha256 == receiptIdSha256 ? e : null;
    }

    public async Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        var (e, _, _) = await FindAsync(scope, envelopeId, ct).ConfigureAwait(false);
        if (e is null || !InboxStatus.IsOpen(e.Status)) return null;
        var lane = await ReadLaneAsync(scope, e.LaneKey, ct).ConfigureAwait(false);
        return lane is null ? null : e.LaneSeq - lane.Head;
    }

    public async Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default)
    {
        var lanesTask = AllLanesAsync(scope, ct);
        var entriesTask = EntriesAsync(scope, ct, new InboxDocumentFilter("status", "in", new[] { InboxStatus.Queued, InboxStatus.Leased, InboxStatus.HandedOff, InboxStatus.Dead }));
        var lanes = await lanesTask.ConfigureAwait(false);
        var entries = await entriesTask.ConfigureAwait(false);
        var open = entries.Where(d => OpenStatuses.Contains(d.Str("status"))).ToList();
        var oldest = open.Count == 0 ? 0 : Math.Max(0, (NowMs - open.Min(d => d.Long("admittedAtMs"))) / 1000.0);
        var top = lanes.Where(l => l.Depth > 0).OrderByDescending(l => l.Depth).ThenBy(l => l.Key, StringComparer.Ordinal).Take(topLanes)
            .Select(l => new InboxLaneDepth(l.Key, l.Depth)).ToList();
        return new InboxStats(open.Count, oldest, entries.Count(d => d.Str("status") == InboxStatus.HandedOff),
            entries.Count(d => d.Str("status") == InboxStatus.Dead), top, lanes.Count);
    }

    public async Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default)
    {
        var docs = status is null ? await EntriesAsync(scope, ct).ConfigureAwait(false)
            : await EntriesAsync(scope, ct, new InboxDocumentFilter("status", "eq", status)).ConfigureAwait(false);
        var page = docs
            .Where(d => cursor is null || string.CompareOrdinal(d.Str("envelopeId"), cursor) > 0)
            .OrderBy(d => d.Str("envelopeId"), StringComparer.Ordinal)
            .Take(limit + 1)
            .ToList();
        var entries = new List<InboxEntry>();
        foreach (var d in page.Take(limit)) entries.Add(await LoadAsync(d, ct).ConfigureAwait(false));
        return new InboxPage(entries, page.Count > limit ? entries[^1].EnvelopeId : null);
    }

    private static InboxEntry Reset(InboxEntry e) =>
        e with { Status = InboxStatus.Queued, Attempts = 0, NextAttemptAtUtc = null, Outcome = null, CompletedAtUtc = null, ExpiresAtUtc = null };

    public async Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (e, etag, _) = await FindAsync(scope, envelopeId, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.Dead) return false;
            var lane = await ReadLaneAsync(scope, e.LaneKey, ct).ConfigureAwait(false);
            var tail = lane?.Tail ?? await MaxSeqAsync(scope, e.LaneKey, ct).ConfigureAwait(false);
            var current = lane ?? new LaneDoc(scope, e.LaneKey, tail + 1, tail, 0, false, "", 0, 0, "", null);
            var ops = new List<InboxDocumentOp>();
            LaneDoc updated;
            if (current.Blocked && current.Head == e.LaneSeq)
            {
                var reset = Reset(e);
                updated = current.Unclaimed() with { Blocked = false, ReadyAtMs = NowMs, HeadId = e.EnvelopeId };
                ops.Add(InboxDocumentOp.Replace(EntryId(envelopeId), EntryFields(reset), etag));
                ops.Add(InboxDocumentOp.Upsert(SlotId(e.LaneKey, e.LaneSeq), SlotFields(reset)));
            }
            else
            {
                var seq = current.Tail + 1;
                var requeued = Reset(e) with { LaneSeq = seq };
                updated = current.Head > current.Tail
                    ? current with { Head = seq, Tail = seq, HeadId = envelopeId, ReadyAtMs = current.Blocked ? 0 : NowMs }
                    : current with { Tail = seq };
                ops.Add(InboxDocumentOp.Replace(EntryId(envelopeId), EntryFields(requeued), etag));
                ops.Add(InboxDocumentOp.Delete(SlotId(e.LaneKey, e.LaneSeq)));
                ops.Add(InboxDocumentOp.Create(SlotId(e.LaneKey, seq), SlotFields(requeued)));
            }
            ops.Add(lane is null ? InboxDocumentOp.Create(LaneId(e.LaneKey), updated.Fields()) : InboxDocumentOp.Replace(LaneId(e.LaneKey), updated.Fields(), lane.ETag));
            if (await _docs.TryBatchAsync(LanePk(scope, e.LaneKey), ops, ct).ConfigureAwait(false))
            {
                Notify(scope);
                return true;
            }
        }
        throw Contended("requeue");
    }

    public async Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (e, etag, _) = await FindAsync(scope, envelopeId, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.Queued) return false;
            var lane = await ReadLaneAsync(scope, e.LaneKey, ct).ConfigureAwait(false);
            if (lane is null) return false;
            var isHead = lane.Head == e.LaneSeq;
            if (isHead && lane.ClaimLive(NowMs)) return false;
            var now = Now;
            var cancelled = e with { Status = InboxStatus.Cancelled, CompletedAtUtc = now, ExpiresAtUtc = now + retention };
            var next = isHead ? await AdvancedAsync(lane, e.LaneSeq, ct).ConfigureAwait(false) ?? Emptied(lane) : lane;
            if (await _docs.TryBatchAsync(LanePk(scope, e.LaneKey),
                [InboxDocumentOp.Replace(EntryId(envelopeId), EntryFields(cancelled), etag),
                 InboxDocumentOp.Upsert(SlotId(e.LaneKey, e.LaneSeq), SlotFields(cancelled)),
                 LaneOp(lane, next)], ct).ConfigureAwait(false))
            {
                Notify(scope);
                return true;
            }
        }
        throw Contended("cancel");
    }

    public async Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (e, etag, _) = await FindAsync(scope, envelopeId, ct).ConfigureAwait(false);
            if (e is null || !InboxStatus.IsTerminal(e.Status)) return false;
            var lane = await ReadLaneAsync(scope, e.LaneKey, ct).ConfigureAwait(false);
            var indexes = await IndexesAsync(scope, envelopeId, e.ReceiptIdSha256, ct).ConfigureAwait(false);
            var ops = new List<InboxDocumentOp> { InboxDocumentOp.Delete(EntryId(envelopeId), etag), InboxDocumentOp.Delete(SlotId(e.LaneKey, e.LaneSeq)) };
            if (lane is { Blocked: true } && lane.Head == e.LaneSeq)
                ops.Add(LaneOp(lane, await AdvancedAsync(lane, e.LaneSeq, ct).ConfigureAwait(false) ?? Emptied(lane)));
            if (await _docs.TryBatchAsync(LanePk(scope, e.LaneKey), ops, ct).ConfigureAwait(false))
            {
                await DropIndexesAsync(indexes, ct).ConfigureAwait(false);
                await DropPayloadAsync(scope, envelopeId, OutOfLine(e)?.Hash ?? "", ct).ConfigureAwait(false);
                Notify(scope);
                return true;
            }
        }
        throw Contended("delete");
    }

    /// <summary>Like an entry's, an output payload too long for one document goes to chunks first, named by <c>payloadHash</c>/<c>payloadChunks</c>.</summary>
    public async Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default)
    {
        var payload = OutOfLine(output.Payload);
        if (payload is not null)
            await WriteChunksAsync(OutputPayloadPk(scope, output.EnvelopeId), payload, new Dictionary<string, object?>
            {
                ["scope"] = scope, ["envelopeId"] = output.EnvelopeId, ["correlationId"] = output.CorrelationId, ["output"] = true
            }, ct).ConfigureAwait(false);
        await _docs.TryBatchAsync(OutputPk(scope, output.CorrelationId), [InboxDocumentOp.Create(OutputId(output.EnvelopeId), new Dictionary<string, object?>
        {
            ["kind"] = "output", ["scope"] = scope, ["envelopeId"] = output.EnvelopeId, ["correlationId"] = output.CorrelationId,
            ["emittedAtMs"] = Ms(output.EmittedAtUtc), ["payloadHash"] = payload?.Hash ?? "", ["payloadChunks"] = (long)(payload?.Chunks.Count ?? 0),
            ["json"] = InboxEntryCodec.SerializeOutput(payload is null ? output : output with { Payload = NoPayload })
        })], ct).ConfigureAwait(false);
    }

    private async Task<InboxOutput> LoadOutputAsync(InboxDocument d, CancellationToken ct)
    {
        var output = InboxEntryCodec.ParseOutput(d.Str("json"));
        var count = d.Long("payloadChunks");
        if (count == 0) return output;
        var json = await ReadChunksAsync(OutputPayloadPk(d.Str("scope"), output.EnvelopeId), d.Str("payloadHash"), count, $"output '{output.EnvelopeId}'", ct).ConfigureAwait(false);
        return output with { Payload = InboxEntryCodec.ParsePayload(json) };
    }

    public async Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default)
    {
        var docs = await _docs.QueryAsync(new InboxDocumentQuery(Pk: OutputPk(scope, correlationId), IdFrom: "o:", IdTo: "o;",
            Filters: [new("emittedAtMs", "ge", Ms(InboxEntryCodec.Truncate(since)))]), ct).ConfigureAwait(false);
        var outputs = new List<InboxOutput>();
        foreach (var d in docs.Where(d => d.Str("scope") == scope && d.Str("correlationId") == correlationId))
            outputs.Add(await LoadOutputAsync(d, ct).ConfigureAwait(false));
        return outputs.OrderBy(o => o.EmittedAtUtc).ThenBy(o => o.EnvelopeId, StringComparer.Ordinal).ToList();
    }

    public async Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default)
    {
        var now = Now;
        var stuck = await EntriesAsync(scope, ct, new InboxDocumentFilter("status", "eq", InboxStatus.HandedOff),
            new InboxDocumentFilter("handedOffAtMs", "le", Ms(now - olderThan))).ConfigureAwait(false);
        var swept = 0;
        foreach (var d in stuck)
        {
            var e = await LoadAsync(d, ct).ConfigureAwait(false);
            if (e.Status != InboxStatus.HandedOff || e.NextAttemptAtUtc > now) continue;
            var done = e with { Status = InboxStatus.Completed, OutputsComplete = false, NextAttemptAtUtc = null, CompletedAtUtc = now, ExpiresAtUtc = now + retention };
            if (await _docs.TryBatchAsync(d.Pk, [InboxDocumentOp.Replace(d.Id, EntryFields(done), d.ETag)], ct).ConfigureAwait(false)) swept++;
        }
        return swept;
    }

    public async Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default)
    {
        var now = NowMs;
        var removed = 0;
        var expired = await _docs.QueryAsync(new InboxDocumentQuery(Filters:
            [new("kind", "eq", "entry"), new("expiresAtMs", "gt", 0L), new("expiresAtMs", "le", now)], Take: max), ct).ConfigureAwait(false);
        foreach (var d in expired)
        {
            if (removed >= max) break;
            var e = InboxEntryCodec.Parse(d.Str("json"));
            if (!InboxStatus.IsTerminal(e.Status)) continue;
            if (e.Status == InboxStatus.Dead && await ReadLaneAsync(e.Scope, e.LaneKey, ct).ConfigureAwait(false) is { Blocked: true } lane && lane.Head == e.LaneSeq)
                continue;
            var indexes = await IndexesAsync(e.Scope, e.EnvelopeId, e.ReceiptIdSha256, ct).ConfigureAwait(false);
            if (!await _docs.TryBatchAsync(d.Pk, [InboxDocumentOp.Delete(d.Id, d.ETag), InboxDocumentOp.Delete(SlotId(e.LaneKey, e.LaneSeq))], ct).ConfigureAwait(false))
                continue;
            await DropIndexesAsync(indexes, ct).ConfigureAwait(false);
            await DropPayloadAsync(e.Scope, e.EnvelopeId, d.Str("payloadHash"), ct).ConfigureAwait(false);
            removed++;
        }
        if (removed < max)
        {
            var old = await _docs.QueryAsync(new InboxDocumentQuery(Filters:
                [new("kind", "eq", "output"), new("emittedAtMs", "le", now - (long)outputRetention.TotalMilliseconds)], Take: max - removed), ct).ConfigureAwait(false);
            foreach (var d in old)
                if (await _docs.TryBatchAsync(d.Pk, [InboxDocumentOp.Delete(d.Id, d.ETag)], ct).ConfigureAwait(false))
                {
                    await DropChunksAsync(OutputPayloadPk(d.Str("scope"), d.Str("envelopeId")), d.Str("payloadHash"), ct).ConfigureAwait(false);
                    removed++;
                }
        }
        if (removed < max)
        {
            // Chunks no stored entry references: written by an admission that then lost a conflict or crashed.
            var orphans = await _docs.QueryAsync(new InboxDocumentQuery(Filters:
                [new("kind", "eq", "payload"), new("createdAtMs", "le", now - (long)OrphanPayloadAge.TotalMilliseconds)], Take: max - removed), ct).ConfigureAwait(false);
            foreach (var d in orphans)
                if (!await PayloadReferencedAsync(d, ct).ConfigureAwait(false)
                    && await _docs.TryBatchAsync(d.Pk, [InboxDocumentOp.Delete(d.Id, d.ETag)], ct).ConfigureAwait(false))
                    removed++;
        }
        return removed;
    }

    public async Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default)
    {
        var open = (await EntriesAsync(scope, ct, new InboxDocumentFilter("status", "in", OpenStatuses)).ConfigureAwait(false)).Count;
        var docs = await _docs.QueryAsync(new InboxDocumentQuery(PkPrefix: ScopePrefix(scope)), ct).ConfigureAwait(false);
        foreach (var d in docs.Where(d => d.Str("scope") == scope))
            await _docs.TryBatchAsync(d.Pk, [InboxDocumentOp.Delete(d.Id)], ct).ConfigureAwait(false);
        lock (_scopeDepth) _scopeDepth.Remove(scope);
        Notify(scope);
        return open;
    }

    public async Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var d = await _docs.ReadAsync(SecretPk(scope), SecretId, ct).ConfigureAwait(false);
            if (d is not null) return Convert.FromBase64String(d.Str("secret"));
            await _docs.TryBatchAsync(SecretPk(scope), [InboxDocumentOp.Create(SecretId, new Dictionary<string, object?>
            {
                ["kind"] = "secret", ["scope"] = scope, ["secret"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            })], ct).ConfigureAwait(false);
        }
        throw Contended("scope secret");
    }

    public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default)
    {
        lock (_listeners) _listeners.Add(onReady);
        if (ct.CanBeCanceled) ct.Register(() => { lock (_listeners) _listeners.Remove(onReady); });
        return Task.CompletedTask;
    }

    private void Notify(string scope)
    {
        Action<string>[] snapshot;
        lock (_listeners) snapshot = [.. _listeners];
        foreach (var cb in snapshot)
        {
            try { cb(scope); } catch { }
        }
    }
}
