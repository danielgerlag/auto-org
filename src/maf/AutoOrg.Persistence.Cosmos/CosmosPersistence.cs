using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using Microsoft.Azure.Cosmos;

namespace AutoOrg.Persistence.Cosmos;

public static class CosmosPersistence
{
    private static readonly ConcurrentDictionary<(string Conn, bool Insecure), CosmosClient> ClientCache = new();
    public static void Register()
    {
        MemoryBackendFactory.Register("cosmos_kv", (storeName, kind, binding, _, _) =>
        {
            var (client, db, container) = BuildClient(binding.Options, "autoorg-memories");
            return new CosmosKvMemoryBackend(storeName, kind, client, db, container);
        });

        ActorStateStoreFactory.Register("cosmos", (binding, _) =>
        {
            var (client, db, container) = BuildClient(binding.Options, "autoorg-actors");
            return new CosmosActorStateStore(client, db, container);
        });

        AgentThreadStoreFactory.Register("cosmos", (binding, _) =>
        {
            var (client, db, container) = BuildClient(binding.Options, "autoorg-threads");
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
            return new CosmosAgentThreadStore(client, db, container, ttl);
        });
    }

    internal static (CosmosClient Client, string Database, string Container) BuildClient(
        IReadOnlyDictionary<string, string>? options,
        string defaultContainer)
    {
        var conn = options is not null && options.TryGetValue("connection_string", out var c) && !string.IsNullOrWhiteSpace(c)
            ? c
            : throw new InvalidOperationException("Missing required 'connection_string' option for Cosmos DB backend.");
        var db = options.GetValueOrDefault("database") ?? "autoorg";
        var container = options.GetValueOrDefault("container") ?? defaultContainer;
        var insecure = string.Equals(options.GetValueOrDefault("disable_ssl_verify"), "true", StringComparison.OrdinalIgnoreCase);

        var client = ClientCache.GetOrAdd((conn, insecure), key =>
        {
            var clientOpts = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway
            };
            if (key.Insecure)
            {
                clientOpts.HttpClientFactory = () => new HttpClient(new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                });
                clientOpts.LimitToEndpoint = true;
            }
            return new CosmosClient(key.Conn, clientOpts);
        });
        return (client, db, container);
    }
}

public sealed class CosmosKvMemoryBackend : IMemoryStoreBackend
{
    private readonly Container _container;
    public string StoreName { get; }
    public MemoryKind Kind { get; }
    public string BackendDescription => $"cosmos_kv ({_container.Id})";
    public string Capabilities => "durable Cosmos items; quarantined proposals; retry-idempotent canonical-first promotion; single-writer curation";

    private sealed class Doc
    {
        public string id { get; set; } = "";
        public string pk { get; set; } = "";
        public string origKey { get; set; } = "";
        public string content { get; set; } = "";
        public string author { get; set; } = "";
    }

    public CosmosKvMemoryBackend(string storeName, MemoryKind kind, CosmosClient client, string database, string container)
    {
        StoreName = storeName;
        Kind = kind;
        var db = client.CreateDatabaseIfNotExistsAsync(database).GetAwaiter().GetResult().Database;
        _container = db.CreateContainerIfNotExistsAsync(new ContainerProperties(container, "/pk")).GetAwaiter().GetResult().Container;
    }

    public IReadOnlyList<string> ReadAll()
    {
        var q = new QueryDefinition("SELECT * FROM c WHERE c.pk = @pk ORDER BY c.id").WithParameter("@pk", StoreName);
        var results = new List<string>();
        using var iter = _container.GetItemQueryIterator<Doc>(q);
        while (iter.HasMoreResults)
        {
            foreach (var d in iter.ReadNextAsync().GetAwaiter().GetResult())
                results.Add(Kind == MemoryKind.Kv && !string.IsNullOrEmpty(d.origKey) ? $"{d.origKey}={d.content}" : d.content);
        }
        return results;
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        if (topK <= 0) return [];
        if (Kind == MemoryKind.Kv && !string.IsNullOrWhiteSpace(queryText))
        {
            try
            {
                var exact = _container.ReadItemAsync<Doc>(SanitizeId(queryText.Trim()), new PartitionKey(StoreName)).GetAwaiter().GetResult().Resource;
                return [$"{exact.origKey}={exact.content}"];
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        }
        return ReadAll().OrderByDescending(c => LexicalSimilarity.Score(queryText, c)).Take(topK).ToList();
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        var id = string.IsNullOrWhiteSpace(key) ? Guid.NewGuid().ToString("N") : SanitizeId(key);
        var doc = new Doc { id = id, pk = StoreName, origKey = key ?? id, content = content, author = author };
        _container.UpsertItemAsync(doc, new PartitionKey(StoreName)).GetAwaiter().GetResult();
    }

    public void Propose(string content, string author)
    {
        var pk = $"{StoreName}__staged";
        var doc = new Doc { id = Guid.NewGuid().ToString("N"), pk = pk, origKey = "", content = content, author = author };
        _container.UpsertItemAsync(doc, new PartitionKey(pk)).GetAwaiter().GetResult();
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
    {
        var pk = $"{StoreName}__staged";
        var q = new QueryDefinition("SELECT * FROM c WHERE c.pk = @pk").WithParameter("@pk", pk);
        var list = new List<(string, string)>();
        using var iter = _container.GetItemQueryIterator<Doc>(q);
        while (iter.HasMoreResults)
            foreach (var d in iter.ReadNextAsync().GetAwaiter().GetResult())
                list.Add((d.author, d.content));
        return list;
    }

    public void ClearStaged()
    {
        var pk = $"{StoreName}__staged";
        var q = new QueryDefinition("SELECT c.id FROM c WHERE c.pk = @pk").WithParameter("@pk", pk);
        using var iter = _container.GetItemQueryIterator<Doc>(q);
        while (iter.HasMoreResults)
            foreach (var d in iter.ReadNextAsync().GetAwaiter().GetResult())
                _container.DeleteItemAsync<Doc>(d.id, new PartitionKey(pk)).GetAwaiter().GetResult();
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        var pk = $"{StoreName}__staged";
        var q = new QueryDefinition("SELECT * FROM c WHERE c.pk = @pk").WithParameter("@pk", pk);
        var docs = new List<Doc>();
        using (var iter = _container.GetItemQueryIterator<Doc>(q))
        {
            while (iter.HasMoreResults)
                docs.AddRange(iter.ReadNextAsync().GetAwaiter().GetResult());
        }
        int promoted = 0;
        foreach (var d in docs)
        {
            if (filter is null || filter(d.content))
            {
                WriteOrAppend("proposal_" + d.id, d.content, d.author);
                promoted++;
            }
            _container.DeleteItemAsync<Doc>(d.id, new PartitionKey(pk)).GetAwaiter().GetResult();
        }
        return promoted;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        if (index < 0) return 0;
        var pk = $"{StoreName}__staged";
        var q = new QueryDefinition("SELECT * FROM c WHERE c.pk = @pk").WithParameter("@pk", pk);
        var docs = new List<Doc>();
        using (var iter = _container.GetItemQueryIterator<Doc>(q))
            while (iter.HasMoreResults)
                docs.AddRange(iter.ReadNextAsync().GetAwaiter().GetResult());
        if (index >= docs.Count) return 0;
        var target = docs[index];
        if (promote) WriteOrAppend("proposal_" + target.id, target.content, target.author);
        _container.DeleteItemAsync<Doc>(target.id, new PartitionKey(pk)).GetAwaiter().GetResult();
        return promote ? 1 : 0;
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        var pk = $"{StoreName}__staged";
        var q = new QueryDefinition("SELECT * FROM c WHERE c.pk = @pk AND c.content = @c")
            .WithParameter("@pk", pk)
            .WithParameter("@c", entry);
        Doc? match = null;
        using (var iter = _container.GetItemQueryIterator<Doc>(q))
            while (iter.HasMoreResults && match is null)
                match = iter.ReadNextAsync().GetAwaiter().GetResult().FirstOrDefault();
        WriteOrAppend(match is null ? null : "proposal_" + match.id, entry, match?.author ?? curator);
        if (match is not null)
            _container.DeleteItemAsync<Doc>(match.id, new PartitionKey(pk)).GetAwaiter().GetResult();
        return 1;
    }

    internal static string SanitizeId(string raw)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        var prefix = new string(raw.Select(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' ? c : '_').ToArray());
        if (prefix.Length > 40) prefix = prefix[..40];
        return $"{prefix}_{hash}";
    }
}

public sealed class CosmosActorStateStore : IActorStateStore
{
    private readonly Container _container;
    public string Capabilities => "durable Cosmos item; conditional atomic record mutation; single-writer turns; at-least-once delivery";

    private sealed class ActorDoc
    {
        public string id { get; set; } = "";
        public string pk { get; set; } = "";
        public string payloadJson { get; set; } = "";
    }

    public CosmosActorStateStore(CosmosClient client, string database, string container = "autoorg-actors")
    {
        var db = client.CreateDatabaseIfNotExistsAsync(database).GetAwaiter().GetResult().Database;
        _container = db.CreateContainerIfNotExistsAsync(new ContainerProperties(container, "/pk")).GetAwaiter().GetResult().Container;
    }

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default)
    {
        var results = new List<ActorPersistedEntry>();
        using var iter = _container.GetItemQueryIterator<ActorDoc>(new QueryDefinition("SELECT * FROM c"));
        while (iter.HasMoreResults)
        {
            foreach (var doc in await iter.ReadNextAsync(ct).ConfigureAwait(false))
            {
                var entry = ActorStateCodec.DeserializeEntry(doc.payloadJson, actors);
                if (entry is not null) results.Add(entry);
            }
        }
        return results;
    }

    public async Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        try
        {
            var response = await _container.ReadItemAsync<ActorDoc>(CosmosKvMemoryBackend.SanitizeId(key), new PartitionKey(actorName), cancellationToken: ct);
            return ActorStateCodec.DeserializeEntry(response.Resource.payloadJson);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public Task CommitAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        ActorDeliveryBatch? batch = null,
        CancellationToken ct = default)
        => MutateAsync(actorName, key, raw => ActorStateCodec.Merge(raw, actorName, key, state, batch), ct);

    private async Task MutateAsync(string actorName, string key, Func<string?, string?> mutation, CancellationToken ct)
    {
        var id = CosmosKvMemoryBackend.SanitizeId(key);
        while (true)
        {
            ItemResponse<ActorDoc>? current = null;
            try { current = await _container.ReadItemAsync<ActorDoc>(id, new PartitionKey(actorName), cancellationToken: ct); }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            var payload = mutation(current?.Resource.payloadJson);
            if (payload is null) return;
            var doc = new ActorDoc { id = id, pk = actorName, payloadJson = payload };
            try
            {
                if (current is null)
                    await _container.CreateItemAsync(doc, new PartitionKey(actorName), cancellationToken: ct);
                else
                    await _container.ReplaceItemAsync(doc, id, new PartitionKey(actorName),
                        new ItemRequestOptions { IfMatchEtag = current.ETag }, ct);
                return;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed || (current is null && ex.StatusCode == HttpStatusCode.Conflict)) { }
        }
    }

    public Task AcknowledgeAsync(
        string actorName,
        string key,
        string batchId,
        CancellationToken ct = default)
        => MutateAsync(actorName, key, raw => raw is null ? null : ActorStateCodec.RemoveBatch(raw, batchId), ct);
}

public sealed class CosmosAgentThreadStore : IAgentThreadStore
{
    private readonly Container _container;
    private readonly TimeSpan? _ttl;
    public string BackendDescription => _ttl is { } t ? $"cosmos ({_container.Id}, ttl={t.TotalHours:0.##}h)" : $"cosmos ({_container.Id})";
    public string Capabilities => "durable framework-specific session JSON; no distributed turn coordination; item/application TTL";

    private sealed class ThreadDoc
    {
        public string id { get; set; } = "";
        public string pk { get; set; } = "";
        public string threadKey { get; set; } = "";
        public string sessionJson { get; set; } = "";
        public string savedAtUtc { get; set; } = "";
        public int? ttl { get; set; }
    }

    public CosmosAgentThreadStore(CosmosClient client, string database, string container = "autoorg-threads", TimeSpan? ttl = null)
    {
        _ttl = ttl;
        var db = client.CreateDatabaseIfNotExistsAsync(database).GetAwaiter().GetResult().Database;
        var props = new ContainerProperties(container, "/pk") { DefaultTimeToLive = -1 };
        _container = db.CreateContainerIfNotExistsAsync(props).GetAwaiter().GetResult().Container;
    }

    public async Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        try
        {
            var resp = await _container.ReadItemAsync<ThreadDoc>(
                CosmosKvMemoryBackend.SanitizeId(threadKey), new PartitionKey(agentName), cancellationToken: ct).ConfigureAwait(false);
            var d = resp.Resource;
            if (_ttl is { } ttl && DateTimeOffset.TryParse(d.savedAtUtc, out var savedAt) && DateTimeOffset.UtcNow - savedAt > ttl)
            {
                await DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
                return null;
            }
            using var doc = JsonDocument.Parse(d.sessionJson);
            return doc.RootElement.Clone();
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        var doc = new ThreadDoc
        {
            id = CosmosKvMemoryBackend.SanitizeId(threadKey),
            pk = agentName,
            threadKey = threadKey,
            sessionJson = serializedSession.GetRawText(),
            savedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            ttl = _ttl is { } t ? Math.Max(1, (int)Math.Ceiling(t.TotalSeconds)) : null
        };
        await _container.UpsertItemAsync(doc, new PartitionKey(agentName), cancellationToken: ct).ConfigureAwait(false);
    }

    public IReadOnlyList<string> ListThreadKeys(string agentName)
    {
        var q = new QueryDefinition("SELECT c.threadKey, c.savedAtUtc FROM c WHERE c.pk = @pk").WithParameter("@pk", agentName);
        var now = DateTimeOffset.UtcNow;
        var list = new List<string>();
        using var iter = _container.GetItemQueryIterator<ThreadDoc>(q);
        while (iter.HasMoreResults)
        {
            foreach (var d in iter.ReadNextAsync().GetAwaiter().GetResult())
            {
                if (_ttl is { } ttl && DateTimeOffset.TryParse(d.savedAtUtc, out var savedAt) && now - savedAt > ttl) continue;
                list.Add(d.threadKey);
            }
        }
        return list.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    public async Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        try
        {
            await _container.DeleteItemAsync<ThreadDoc>(
                CosmosKvMemoryBackend.SanitizeId(threadKey), new PartitionKey(agentName), cancellationToken: ct).ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
    }
}
