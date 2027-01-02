using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Azure.Identity;
using Microsoft.Azure.Cosmos;

namespace AutoOrg.Persistence.Cosmos;

public static class CosmosPersistence
{
    private readonly record struct ClientCacheKey(string Mode, string Target, string ManagedIdentityClientId, bool Insecure);
    private static readonly ConcurrentDictionary<ClientCacheKey, CosmosClient> ClientCache = new();
    public static void Register() => Register(RuntimeProviders.Global);

    public static void Register(RuntimeProviders providers)
    {
        providers.RegisterMemory("cosmos_kv", (storeName, kind, binding, _, _) =>
        {
            var (client, db, container, usesEntraId) = BuildClient(binding.Options, "autoorg-memories");
            return new CosmosKvMemoryBackend(storeName, kind, client, db, container, ensureCreated: !usesEntraId);
        });

        providers.RegisterActor("cosmos", (binding, _) =>
        {
            var (client, db, container, usesEntraId) = BuildClient(binding.Options, "autoorg-actors");
            return new CosmosActorStateStore(client, db, container, ensureCreated: !usesEntraId);
        });

        providers.RegisterReminder("cosmos", (binding, _) =>
        {
            var remOpts = binding.Options is not null
                ? new Dictionary<string, string>(binding.Options, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (remOpts.TryGetValue("reminders_container", out var rc) && !string.IsNullOrWhiteSpace(rc))
                remOpts["container"] = rc;
            else
                remOpts.Remove("container");
            var (client, db, container, usesEntraId) = BuildClient(remOpts, "autoorg-reminders");
            return new CosmosReminderStore(client, db, container, ensureCreated: !usesEntraId);
        });

        providers.RegisterThread("cosmos", (binding, _) =>
        {
            var (client, db, container, usesEntraId) = BuildClient(binding.Options, "autoorg-threads");
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
            return new CosmosAgentThreadStore(client, db, container, ttl, ensureCreated: !usesEntraId);
        });

        providers.RegisterInbox("cosmos", (binding, _) =>
        {
            var inboxOpts = binding.Options is not null
                ? new Dictionary<string, string>(binding.Options, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (inboxOpts.TryGetValue("inbox_container", out var ic) && !string.IsNullOrWhiteSpace(ic))
                inboxOpts["container"] = ic;
            else
                inboxOpts.Remove("container");
            var (client, db, container, usesEntraId) = BuildClient(inboxOpts, "autoorg-inbox");
            return new DocumentInboxStore(new CosmosInboxDocumentStore(client, db, container, ensureCreated: !usesEntraId));
        });
    }

    internal static (CosmosClient Client, string Database, string Container, bool UsesEntraId) BuildClient(
        IReadOnlyDictionary<string, string>? options,
        string defaultContainer)
    {
        var conn = options is not null && options.TryGetValue("connection_string", out var c) && !string.IsNullOrWhiteSpace(c)
            ? c.Trim()
            : null;
        var endpoint = options is not null && options.TryGetValue("endpoint", out var e) && !string.IsNullOrWhiteSpace(e)
            ? e.Trim()
            : null;
        if (conn is null && endpoint is null)
            throw new InvalidOperationException("Missing required 'connection_string' or 'endpoint' option for Cosmos DB backend.");
        if (conn is not null && endpoint is not null)
            throw new InvalidOperationException("Specify either 'connection_string' or 'endpoint' for Cosmos DB backend, not both.");

        var usesEntraId = conn is null;
        Uri? parsedEndpoint = null;
        if (usesEntraId && (!Uri.TryCreate(endpoint, UriKind.Absolute, out parsedEndpoint) || parsedEndpoint.Scheme is not ("https" or "http")))
            throw new InvalidOperationException($"Invalid Cosmos DB 'endpoint' URI: '{endpoint}'.");

        var managedIdentityClientId = options is not null
            && options.TryGetValue("managed_identity_client_id", out var cid)
            && !string.IsNullOrWhiteSpace(cid)
            ? cid.Trim()
            : "";
        if (!usesEntraId && managedIdentityClientId.Length > 0)
            throw new InvalidOperationException("'managed_identity_client_id' cannot be combined with 'connection_string'; use 'endpoint' for Entra ID authentication.");

        var db = options?.GetValueOrDefault("database") ?? "autoorg";
        var container = options?.GetValueOrDefault("container") ?? defaultContainer;
        var insecure = string.Equals(options?.GetValueOrDefault("disable_ssl_verify"), "true", StringComparison.OrdinalIgnoreCase);

        var cacheKey = usesEntraId
            ? new ClientCacheKey("endpoint", parsedEndpoint!.AbsoluteUri, managedIdentityClientId, insecure)
            : new ClientCacheKey("connection_string", conn!, "", insecure);

        var client = ClientCache.GetOrAdd(cacheKey, key =>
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
            if (key.Mode == "endpoint")
            {
                var credOpts = new DefaultAzureCredentialOptions();
                if (!string.IsNullOrEmpty(key.ManagedIdentityClientId))
                    credOpts.ManagedIdentityClientId = key.ManagedIdentityClientId;
                return new CosmosClient(key.Target, new DefaultAzureCredential(credOpts), clientOpts);
            }
            return new CosmosClient(key.Target, clientOpts);
        });
        return (client, db, container, usesEntraId);
    }

    internal static Container ResolveContainer(
        CosmosClient client,
        string database,
        string container,
        bool enableTtl = false,
        bool ensureCreated = true)
    {
        if (!ensureCreated)
            return client.GetContainer(database, container);
        try
        {
            var db = client.CreateDatabaseIfNotExistsAsync(database).GetAwaiter().GetResult().Database;
            var props = new ContainerProperties(container, "/pk");
            if (enableTtl) props.DefaultTimeToLive = -1;
            return db.CreateContainerIfNotExistsAsync(props).GetAwaiter().GetResult().Container;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            // Data-plane Entra ID RBAC roles cannot invoke control-plane CreateDatabase/CreateContainer;
            // fall back to binding directly to the pre-provisioned container.
            return client.GetContainer(database, container);
        }
    }

    // JSON text responses: the vnext emulator's binary query encoding is not readable by this SDK version.
    internal static QueryRequestOptions JsonTextQueryOptions(PartitionKey? pk = null) => new()
    {
        PartitionKey = pk,
        AddRequestHeaders = h => h.Set("x-ms-cosmos-supported-serialization-formats", "JsonText")
    };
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
        : this(storeName, kind, client, database, container, ensureCreated: true) { }

    internal CosmosKvMemoryBackend(string storeName, MemoryKind kind, CosmosClient client, string database, string container, bool ensureCreated)
    {
        StoreName = storeName;
        Kind = kind;
        _container = CosmosPersistence.ResolveContainer(client, database, container, ensureCreated: ensureCreated);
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
    private readonly ConditionalBatchLeases _leases;
    public bool IsDistributed => true;
    public string Capabilities => "durable Cosmos item; conditional atomic record mutation; ETag-conditional outbox leases; renewable ETag-fenced actor turns; at-least-once delivery";

    private sealed class ActorDoc
    {
        public string id { get; set; } = "";
        public string pk { get; set; } = "";
        public string payloadJson { get; set; } = "";
    }

    public CosmosActorStateStore(CosmosClient client, string database, string container = "autoorg-actors")
        : this(client, database, container, ensureCreated: true) { }

    internal CosmosActorStateStore(CosmosClient client, string database, string container, bool ensureCreated)
    {
        _container = CosmosPersistence.ResolveContainer(client, database, container, ensureCreated: ensureCreated);
        _leases = new ConditionalBatchLeases(new CosmosBatchLeaseRecords(_container));
    }

    public Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => new CosmosTurn(_container, actorName, key).OpenAsync(ct);

    // Match CosmosActorStateStore._lock_doc in autoorg-core. No payloadJson, so
    // actor scans ignore these documents even when the owner has crashed.
    private sealed record LockDoc(string id, string pk, string owner, long expiresAtMs, string kind = "actor_lock");

    private sealed class CosmosTurn(Container container, string actor, string key) : LeasedActorTurn
    {
        private readonly PartitionKey _pk = new(actor);
        private readonly string _id = CosmosKvMemoryBackend.SanitizeId(key);
        private string LockId => "actor-lock~" + _id;
        private LockDoc Lease(long expires) => new(LockId, actor, Owner, expires);

        public Task<IAsyncDisposable> OpenAsync(CancellationToken ct) => AcquireAsync(ct);

        protected override async Task<string?> TryAcquireAsync(long now, long expires, CancellationToken ct)
        {
            ItemResponse<LockDoc>? old = null;
            try { old = await container.ReadItemAsync<LockDoc>(LockId, _pk, cancellationToken: ct); }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            if (old is not null && old.Resource.expiresAtMs > now) return null;
            try
            {
                return old is null
                    ? (await container.CreateItemAsync(Lease(expires), _pk, cancellationToken: ct)).ETag
                    : await RenewAsync(old.ETag, expires, ct);
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound
                or HttpStatusCode.PreconditionFailed) { return null; }
        }

        protected override async Task<string?> RenewAsync(string etag, long expires, CancellationToken ct)
            => (await container.ReplaceItemAsync(Lease(expires), LockId, _pk,
                new ItemRequestOptions { IfMatchEtag = etag }, ct)).ETag;

        protected override async Task ReleaseAsync(string etag, CancellationToken ct)
        {
            try { await container.DeleteItemAsync<LockDoc>(LockId, _pk, new ItemRequestOptions { IfMatchEtag = etag }, ct); }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed) { }
        }

        protected override async Task<string?> WriteAsync(string etag, long expires, ActorInstanceState state,
            ActorDeliveryBatch? batch, CancellationToken ct)
        {
            for (int attempt = 0; attempt < 32; attempt++)
            {
                ItemResponse<ActorDoc>? current = null;
                try { current = await container.ReadItemAsync<ActorDoc>(_id, _pk, cancellationToken: ct); }
                catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
                var doc = new ActorDoc
                {
                    id = _id, pk = actor,
                    payloadJson = ActorStateCodec.Merge(current?.Resource.payloadJson, actor, key, state, batch)
                };
                var tx = container.CreateTransactionalBatch(_pk).ReplaceItem(LockId, Lease(expires),
                    new TransactionalBatchItemRequestOptions { IfMatchEtag = etag });
                if (current is null) tx.CreateItem(doc);
                else tx.ReplaceItem(_id, doc, new TransactionalBatchItemRequestOptions { IfMatchEtag = current.ETag });
                using var result = await tx.ExecuteAsync(ct);
                if (result.IsSuccessStatusCode) return result[0].ETag;
                if (result.StatusCode is not (HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound))
                    throw new InvalidOperationException($"Cosmos actor turn transaction failed with status {result.StatusCode}.");
                // Re-read and merge only on an actor conflict (e.g. concurrent acknowledgement).
                if (result[0].StatusCode != HttpStatusCode.FailedDependency) return null;
            }
            throw new InvalidOperationException("Too many concurrent Cosmos actor mutations.");
        }
    }

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default)
    {
        var results = new List<ActorPersistedEntry>();
        using var iter = _container.GetItemQueryStreamIterator(
            new QueryDefinition("SELECT * FROM c WHERE IS_DEFINED(c.payloadJson)"),
            requestOptions: CosmosPersistence.JsonTextQueryOptions());
        while (iter.HasMoreResults)
        {
            using var page = await iter.ReadNextAsync(ct).ConfigureAwait(false);
            page.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(page.Content, cancellationToken: ct).ConfigureAwait(false);
            foreach (var item in doc.RootElement.GetProperty("Documents").EnumerateArray())
            {
                if (!item.TryGetProperty("payloadJson", out var payloadEl) || payloadEl.ValueKind != JsonValueKind.String)
                    continue;
                var entry = ActorStateCodec.DeserializeEntry(payloadEl.GetString()!, actors);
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
            return ActorStateCodec.DeserializeEntry(response.Resource.payloadJson, actor);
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

    public async Task AcknowledgeAsync(
        string actorName,
        string key,
        string batchId,
        CancellationToken ct = default)
    {
        await MutateAsync(actorName, key, raw => raw is null ? null : ActorStateCodec.RemoveBatch(raw, batchId), ct).ConfigureAwait(false);
        await _leases.ForgetAsync(actorName, key, batchId, ct).ConfigureAwait(false);
    }

    public async Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
    {
        ActorDeliveryBatch? updated = null;
        await MutateAsync(actorName, key, raw => raw is null ? null : ActorStateCodec.RecordBatchFailure(raw, batchId, failure, out updated), ct).ConfigureAwait(false);
        if (updated?.Dead == true)
            await _leases.ForgetAsync(actorName, key, batchId, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
    {
        bool requeued = false;
        var written = await MutateClaimedAsync(actorName, key, batchId, owner,
            raw => ActorStateCodec.RequeueBatch(raw, batchId, dead, restartWindow, deliveredThrough, out requeued), false, ct).ConfigureAwait(false);
        return written && requeued;
    }

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(
        IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
        => await _leases.FilterUnleasedStaleAsync(await LoadAllAsync(actors, ct).ConfigureAwait(false), minAge, ct).ConfigureAwait(false);

    public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        => _leases.TryClaimAsync(actorName, key, batchId, owner, lease, ct);

    public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => _leases.ReleaseAsync(actorName, key, batchId, owner, ct);

    public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => MutateClaimedAsync(actorName, key, batchId, owner, raw => ActorStateCodec.RemoveBatch(raw, batchId), true, ct);

    public async Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(
        string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
    {
        ActorDeliveryBatch? updated = null;
        var committed = await MutateClaimedAsync(actorName, key, batchId, owner,
            raw => ActorStateCodec.RecordBatchFailure(raw, batchId, failure, out updated), false, ct).ConfigureAwait(false);
        return committed ? updated : null;
    }

    public Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
    {
        if (deliveredThrough < 0) throw new ArgumentOutOfRangeException(nameof(deliveredThrough));
        return MutateClaimedAsync(actorName, key, batchId, owner,
            raw => ActorStateCodec.AdvanceBatchCursor(raw, batchId, deliveredThrough), false, ct);
    }

    private async Task<bool> MutateClaimedAsync(string actorName, string key, string batchId, string owner,
        Func<string, string?> mutate, bool removeClaim, CancellationToken ct)
    {
        var actorId = CosmosKvMemoryBackend.SanitizeId(key);
        var claimId = CosmosBatchLeaseRecords.ClaimId(key, batchId);
        var pk = new PartitionKey(actorName);
        for (int attempt = 0; attempt < 32; attempt++)
        {
            var claim = await _leases.ReadAsync(actorName, key, batchId, ct).ConfigureAwait(false);
            if (claim is null || claim.Owner != owner || claim.Until <= DateTimeOffset.UtcNow)
                return false;
            ItemResponse<ActorDoc> actorResp;
            try { actorResp = await _container.ReadItemAsync<ActorDoc>(actorId, pk, cancellationToken: ct).ConfigureAwait(false); }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return false; }

            var nextPayload = mutate(actorResp.Resource.payloadJson);
            if (nextPayload is null) return false;

            // Atomically condition the batch mutation on both the live claim ETag and the actor record ETag in the same partition.
            var claimDoc = CosmosBatchLeaseRecords.CreateDoc(actorName, key, batchId, claim.Owner, claim.Until);
            var actorDoc = new ActorDoc { id = actorId, pk = actorName, payloadJson = nextPayload };
            var transaction = _container.CreateTransactionalBatch(pk);
            var options = new TransactionalBatchItemRequestOptions { IfMatchEtag = claim.ETag };
            if (removeClaim) transaction.DeleteItem(claimId, options);
            else transaction.ReplaceItem(claimId, claimDoc, options);
            using var batchResp = await transaction
                .ReplaceItem(actorId, actorDoc, new TransactionalBatchItemRequestOptions { IfMatchEtag = actorResp.ETag })
                .ExecuteAsync(ct).ConfigureAwait(false);
            if (batchResp.IsSuccessStatusCode) return true;
            if (batchResp.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound) continue;
            throw new InvalidOperationException($"Cosmos claimed outbox transaction failed with status {batchResp.StatusCode}.");
        }
        return false;
    }

    public async Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        long count = 0;
        DateTimeOffset? oldest = null;
        var q = actorPrefix is null
            ? new QueryDefinition("SELECT c.payloadJson FROM c WHERE IS_DEFINED(c.payloadJson)")
            : new QueryDefinition("SELECT c.payloadJson FROM c WHERE IS_DEFINED(c.payloadJson) AND STARTSWITH(c.pk, @pfx)")
                .WithParameter("@pfx", actorPrefix);
        using var iter = _container.GetItemQueryIterator<ActorDoc>(q);
        while (iter.HasMoreResults)
        {
            foreach (var doc in await iter.ReadNextAsync(ct).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(doc.payloadJson))
                    ActorStateCodec.AccumulatePendingBatchStats(doc.payloadJson, actorPrefix, ref count, ref oldest);
            }
        }
        double age = oldest is { } o ? Math.Max(0, (DateTimeOffset.UtcNow - o).TotalSeconds) : 0;
        return new OutboxBacklogStats(count, age);
    }
}

/// <summary>
/// Outbox lease items stored beside the actor items (same container and partition), told apart by an id
/// containing <c>~</c>, which <see cref="CosmosKvMemoryBackend.SanitizeId"/> never produces.
/// </summary>
internal sealed class CosmosBatchLeaseRecords(Container container) : IBatchLeaseRecords
{
    private sealed class ClaimDoc
    {
        public string id { get; set; } = "";
        public string pk { get; set; } = "";
        public string claimedBy { get; set; } = "";
        public long claimedUntilMs { get; set; }
    }

    internal static string ClaimId(string key, string batchId) => Id(key, batchId);
    internal static object CreateDoc(string actorName, string key, string batchId, string owner, DateTimeOffset until)
        => Doc(actorName, key, batchId, owner, until);

    private static string Id(string key, string batchId)
        => "outbox-claim~" + CosmosKvMemoryBackend.SanitizeId(key) + "~" + CosmosKvMemoryBackend.SanitizeId(batchId);

    public async Task<BatchLeaseRecord?> ReadAsync(string actorName, string key, string batchId, CancellationToken ct)
    {
        try
        {
            var response = await container.ReadItemAsync<ClaimDoc>(Id(key, batchId), new PartitionKey(actorName), cancellationToken: ct).ConfigureAwait(false);
            return new BatchLeaseRecord(response.Resource.claimedBy, DateTimeOffset.FromUnixTimeMilliseconds(response.Resource.claimedUntilMs), response.ETag);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task<bool> TryCreateAsync(string actorName, string key, string batchId, string owner, DateTimeOffset until, CancellationToken ct)
    {
        try
        {
            await container.CreateItemAsync(Doc(actorName, key, batchId, owner, until), new PartitionKey(actorName), cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict) { return false; }
    }

    public async Task<bool> TryReplaceAsync(string actorName, string key, string batchId, string owner, DateTimeOffset until, string etag, CancellationToken ct)
    {
        try
        {
            await container.ReplaceItemAsync(Doc(actorName, key, batchId, owner, until), Id(key, batchId), new PartitionKey(actorName),
                new ItemRequestOptions { IfMatchEtag = etag }, ct).ConfigureAwait(false);
            return true;
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound) { return false; }
    }

    public async Task DeleteAsync(string actorName, string key, string batchId, string? etag, CancellationToken ct)
    {
        try
        {
            await container.DeleteItemAsync<ClaimDoc>(Id(key, batchId), new PartitionKey(actorName),
                etag is null ? null : new ItemRequestOptions { IfMatchEtag = etag }, ct).ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound) { }
    }

    private static ClaimDoc Doc(string actorName, string key, string batchId, string owner, DateTimeOffset until)
        => new() { id = Id(key, batchId), pk = actorName, claimedBy = owner, claimedUntilMs = until.ToUnixTimeMilliseconds() };
}

public sealed class CosmosAgentThreadStore : IAgentThreadStore
{
    private readonly Container _container;
    private readonly TimeSpan? _ttl;
    public string BackendDescription => _ttl is { } t ? $"cosmos ({_container.Id}, ttl={t.TotalHours:0.##}h)" : $"cosmos ({_container.Id})";
    public string Capabilities => "durable framework-specific session JSON; no distributed turn coordination; item/application TTL";

    internal sealed class ThreadDoc
    {
        public string id { get; set; } = "";
        public string pk { get; set; } = "";
        public string threadKey { get; set; } = "";
        public string sessionJson { get; set; } = "";
        public string savedAtUtc { get; set; } = "";
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? ttl { get; set; }
    }

    public CosmosAgentThreadStore(CosmosClient client, string database, string container = "autoorg-threads", TimeSpan? ttl = null)
        : this(client, database, container, ttl, ensureCreated: true) { }

    internal CosmosAgentThreadStore(CosmosClient client, string database, string container, TimeSpan? ttl, bool ensureCreated)
    {
        _ttl = ttl;
        _container = CosmosPersistence.ResolveContainer(client, database, container, enableTtl: true, ensureCreated: ensureCreated);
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

    internal ThreadDoc BuildThreadDoc(string agentName, string threadKey, JsonElement serializedSession) => new()
    {
        id = CosmosKvMemoryBackend.SanitizeId(threadKey),
        pk = agentName,
        threadKey = threadKey,
        sessionJson = serializedSession.GetRawText(),
        savedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
        ttl = _ttl is { } t ? Math.Max(1, (int)Math.Ceiling(t.TotalSeconds)) : null
    };

    public async Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        var doc = BuildThreadDoc(agentName, threadKey, serializedSession);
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

/// <summary>
/// Azure Cosmos DB durable reminder store with optimistic `_etag` (`IfMatchEtag`) claims preventing double-fire
/// across pods, exact-deadline `PeekNextDueAsync`, and instant local wakeup on `ScheduleAsync`.
/// </summary>
public sealed class CosmosReminderStore : IReminderStore
{
    private sealed class ReminderDoc
    {
        public string id { get; set; } = "";
        public string pk { get; set; } = "";
        public string actorName { get; set; } = "";
        public string actorKey { get; set; } = "";
        public string reminderName { get; set; } = "";
        public string correlationId { get; set; } = "";
        public string scheduleId { get; set; } = "";
        public long nextDueEpochMs { get; set; }
        public long? periodMs { get; set; }
        public long tickSeq { get; set; }
        public string? _etag { get; set; }
    }

    private readonly Container _container;
    private readonly object _lock = new();
    private readonly List<Action<DateTimeOffset?>> _wakeupListeners = [];

    public TimeSpan SafetyReconcileInterval => TimeSpan.FromSeconds(2);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    public CosmosReminderStore(CosmosClient client, string databaseName, string containerName = "autoorg-reminders")
        : this(client, databaseName, containerName, ensureCreated: true) { }

    internal CosmosReminderStore(CosmosClient client, string databaseName, string containerName, bool ensureCreated)
    {
        _container = CosmosPersistence.ResolveContainer(client, databaseName, containerName, ensureCreated: ensureCreated);
    }

    internal static string DocId(string key, string reminderName)
        => CosmosKvMemoryBackend.SanitizeId($"{key}\x1F{reminderName}");

    public async Task ScheduleAsync(
        string actorName,
        string key,
        string reminderName,
        string correlationId,
        TimeSpan after,
        TimeSpan? every = null,
        CancellationToken ct = default)
    {
        var dueAt = DateTimeOffset.UtcNow + (after < TimeSpan.Zero ? TimeSpan.Zero : after);
        var doc = new ReminderDoc
        {
            id = DocId(key, reminderName),
            pk = actorName,
            actorName = actorName,
            actorKey = key,
            reminderName = reminderName,
            correlationId = correlationId,
            scheduleId = Guid.NewGuid().ToString("N")[..8],
            nextDueEpochMs = dueAt.ToUnixTimeMilliseconds(),
            periodMs = every is { } ev && ev > TimeSpan.Zero ? (long)ev.TotalMilliseconds : null,
            tickSeq = 0
        };
        await _container.UpsertItemAsync(doc, new PartitionKey(actorName), cancellationToken: ct).ConfigureAwait(false);
        List<Action<DateTimeOffset?>> listeners;
        lock (_lock) listeners = _wakeupListeners.ToList();
        foreach (var cb in listeners)
        {
            try { cb(dueAt); } catch { }
        }
    }

    public async Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
    {
        try
        {
            await _container.DeleteItemAsync<ReminderDoc>(DocId(key, reminderName), new PartitionKey(actorName),
                cancellationToken: ct).ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
    }

    public async Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var q = actorPrefix is null
            ? new QueryDefinition("SELECT VALUE MIN(c.nextDueEpochMs) FROM c")
            : new QueryDefinition("SELECT VALUE MIN(c.nextDueEpochMs) FROM c WHERE STARTSWITH(c.actorName, @pfx)").WithParameter("@pfx", actorPrefix);
        await foreach (var v in QueryAsync<long?>(q, ct).ConfigureAwait(false))
            if (v is { } ms and > 0)
                return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return null;
    }

    public async Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();
        var leaseUntilMs = (now + LeaseDuration).ToUnixTimeMilliseconds();
        var q = actorPrefix is null
            ? new QueryDefinition("SELECT * FROM c WHERE c.nextDueEpochMs <= @now").WithParameter("@now", nowMs)
            : new QueryDefinition("SELECT * FROM c WHERE c.nextDueEpochMs <= @now AND STARTSWITH(c.actorName, @pfx)")
                .WithParameter("@now", nowMs)
                .WithParameter("@pfx", actorPrefix);

        var claimed = new List<DueReminderTick>();
        await foreach (var doc in QueryAsync<ReminderDoc>(q, ct).ConfigureAwait(false))
        {
            long nextSeq = doc.tickSeq + 1;
            var opts = new ItemRequestOptions { IfMatchEtag = doc._etag };
            try
            {
                doc.nextDueEpochMs = leaseUntilMs;
                await _container.ReplaceItemAsync(doc, doc.id, new PartitionKey(doc.pk), opts, ct).ConfigureAwait(false);
                claimed.Add(new DueReminderTick(doc.actorName, doc.actorKey, doc.reminderName, doc.correlationId, nextSeq, doc.scheduleId,
                    DateTimeOffset.FromUnixTimeMilliseconds(nowMs), doc.periodMs is > 0 ? TimeSpan.FromMilliseconds(doc.periodMs.Value) : null));
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound) { }
        }
        return claimed;
    }

    public async Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
    {
        var pk = new PartitionKey(tick.ActorName);
        var id = DocId(tick.Key, tick.ReminderName);
        try
        {
            var current = await _container.ReadItemAsync<ReminderDoc>(id, pk, cancellationToken: ct).ConfigureAwait(false);
            var doc = current.Resource;
            if (doc.scheduleId != tick.ScheduleId || doc.tickSeq != tick.TickSeq - 1) return;
            var options = new ItemRequestOptions { IfMatchEtag = current.ETag };
            if (tick.Period is { } period)
            {
                doc.tickSeq = tick.TickSeq;
                doc.nextDueEpochMs = (tick.ClaimedAt + period).ToUnixTimeMilliseconds();
                await _container.ReplaceItemAsync(doc, id, pk, options, ct).ConfigureAwait(false);
            }
            else
                await _container.DeleteItemAsync<ReminderDoc>(id, pk, options, ct).ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound) { }
    }

    public async Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var q = actorPrefix is null
            ? new QueryDefinition("SELECT * FROM c")
            : new QueryDefinition("SELECT * FROM c WHERE STARTSWITH(c.actorName, @pfx)").WithParameter("@pfx", actorPrefix);
        var list = new List<ScheduledReminderInfo>();
        await foreach (var d in QueryAsync<ReminderDoc>(q, ct).ConfigureAwait(false))
            list.Add(new ScheduledReminderInfo(
                d.actorName, d.actorKey, d.reminderName, d.correlationId,
                DateTimeOffset.FromUnixTimeMilliseconds(d.nextDueEpochMs),
                d.periodMs is { } pms ? TimeSpan.FromMilliseconds(pms) : null,
                d.tickSeq));
        return list.OrderBy(x => x.NextDueAt).ToList();
    }

    private async IAsyncEnumerable<T> QueryAsync<T>(QueryDefinition query, [EnumeratorCancellation] CancellationToken ct)
    {
        using var iter = _container.GetItemQueryStreamIterator(query, requestOptions: CosmosPersistence.JsonTextQueryOptions());
        while (iter.HasMoreResults)
        {
            using var page = await iter.ReadNextAsync(ct).ConfigureAwait(false);
            page.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(page.Content, cancellationToken: ct).ConfigureAwait(false);
            foreach (var item in json.RootElement.GetProperty("Documents").EnumerateArray())
                yield return item.Deserialize<T>()!;
        }
    }

    public Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
    {
        lock (_lock) _wakeupListeners.Add(onEarlierDue);
        if (ct.CanBeCanceled)
            ct.Register(() => { lock (_lock) _wakeupListeners.Remove(onEarlierDue); });
        return Task.CompletedTask;
    }
}

/// <summary>
/// <see cref="IInboxDocumentStore"/> on one Cosmos DB container (partition key path <c>/pk</c>, default
/// <c>autoorg-inbox</c>): each document is an item <c>{ id, pk, ...fields }</c>, conditional writes use <c>_etag</c>, and
/// batches are transactional batches.
/// </summary>
public sealed class CosmosInboxDocumentStore : IInboxDocumentStore
{
    private static readonly HashSet<string> SystemFields = new(StringComparer.Ordinal) { "id", "pk", "_rid", "_self", "_etag", "_attachments", "_ts" };
    private static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Container _container;

    public CosmosInboxDocumentStore(CosmosClient client, string database, string container)
        : this(client, database, container, ensureCreated: true) { }

    internal CosmosInboxDocumentStore(CosmosClient client, string database, string container, bool ensureCreated)
    {
        _container = CosmosPersistence.ResolveContainer(client, database, container, ensureCreated: ensureCreated);
    }

    private static MemoryStream ToStream(string pk, string id, IReadOnlyDictionary<string, object?> fields)
    {
        var o = new System.Text.Json.Nodes.JsonObject { ["id"] = id, ["pk"] = pk };
        foreach (var (k, v) in fields)
        {
            o[k] = v switch
            {
                null => null,
                string s => System.Text.Json.Nodes.JsonValue.Create(s),
                long l => System.Text.Json.Nodes.JsonValue.Create(l),
                int i => System.Text.Json.Nodes.JsonValue.Create((long)i),
                bool b => System.Text.Json.Nodes.JsonValue.Create(b),
                _ => throw new ArgumentOutOfRangeException(k, v, null)
            };
        }
        return new MemoryStream(Encoding.UTF8.GetBytes(o.ToJsonString(RelaxedJson)));
    }

    private static InboxDocument FromJson(JsonElement e)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject())
        {
            if (SystemFields.Contains(p.Name)) continue;
            fields[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Number => p.Value.TryGetInt64(out var l) ? l : (long)p.Value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }
        return new InboxDocument(e.GetProperty("pk").GetString()!, e.GetProperty("id").GetString()!, fields,
            e.TryGetProperty("_etag", out var etag) ? etag.GetString() : null);
    }

    public async Task<InboxDocument?> ReadAsync(string pk, string id, CancellationToken ct = default)
    {
        using var resp = await _container.ReadItemStreamAsync(id, new PartitionKey(pk), cancellationToken: ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(resp.Content, cancellationToken: ct).ConfigureAwait(false);
        return FromJson(doc.RootElement);
    }

    public async Task<IReadOnlyList<InboxDocument>> QueryAsync(InboxDocumentQuery q, CancellationToken ct = default)
    {
        var clauses = new List<string>();
        var parameters = new List<(string Name, object Value)>();
        string Param(object value)
        {
            var name = $"@p{parameters.Count}";
            parameters.Add((name, value));
            return name;
        }
        if (q.Pk is not null) clauses.Add($"c.pk = {Param(q.Pk)}");
        if (q.PkPrefix is not null) clauses.Add($"STARTSWITH(c.pk, {Param(q.PkPrefix)})");
        if (q.IdFrom is not null) clauses.Add($"c.id >= {Param(q.IdFrom)}");
        if (q.IdTo is not null) clauses.Add($"c.id < {Param(q.IdTo)}");
        foreach (var f in q.Filters ?? [])
            clauses.Add(f.Op switch
            {
                "in" => $"ARRAY_CONTAINS({Param(f.Value)}, c[\"{f.Field}\"])",
                "eq" => $"c[\"{f.Field}\"] = {Param(f.Value)}",
                "lt" => $"c[\"{f.Field}\"] < {Param(f.Value)}",
                "le" => $"c[\"{f.Field}\"] <= {Param(f.Value)}",
                "gt" => $"c[\"{f.Field}\"] > {Param(f.Value)}",
                "ge" => $"c[\"{f.Field}\"] >= {Param(f.Value)}",
                _ => throw new ArgumentOutOfRangeException(nameof(q), f.Op, null)
            });
        var sql = (q.Take is { } take ? $"SELECT TOP {take} * FROM c" : "SELECT * FROM c")
            + (clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "")
            + (q.Pk is not null ? " ORDER BY c.id" : "");
        var definition = new QueryDefinition(sql);
        foreach (var (name, value) in parameters) definition = definition.WithParameter(name, value);
        var options = CosmosPersistence.JsonTextQueryOptions(q.Pk is not null ? new PartitionKey(q.Pk) : null);
        var list = new List<InboxDocument>();
        using var it = _container.GetItemQueryStreamIterator(definition, requestOptions: options);
        while (it.HasMoreResults)
        {
            using var page = await it.ReadNextAsync(ct).ConfigureAwait(false);
            page.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(page.Content, cancellationToken: ct).ConfigureAwait(false);
            foreach (var item in doc.RootElement.GetProperty("Documents").EnumerateArray()) list.Add(FromJson(item));
            if (q.Take is { } t && list.Count >= t) break;
        }
        return list;
    }

    public async Task<bool> TryBatchAsync(string pk, IReadOnlyList<InboxDocumentOp> ops, CancellationToken ct = default)
    {
        var batch = _container.CreateTransactionalBatch(new PartitionKey(pk));
        foreach (var op in ops)
        {
            var conditional = op.ETag is null ? null : new TransactionalBatchItemRequestOptions { IfMatchEtag = op.ETag };
            batch = op.Kind switch
            {
                InboxDocumentOpKind.Create => batch.CreateItemStream(ToStream(pk, op.Id, op.Fields!)),
                InboxDocumentOpKind.Replace => batch.ReplaceItemStream(op.Id, ToStream(pk, op.Id, op.Fields!), conditional),
                InboxDocumentOpKind.Upsert => batch.UpsertItemStream(ToStream(pk, op.Id, op.Fields!)),
                _ => batch.DeleteItem(op.Id, conditional)
            };
        }
        using var resp = await batch.ExecuteAsync(ct).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return true;
        var failed = Enumerable.Range(0, resp.Count).Select(i => resp[i].StatusCode).Append(resp.StatusCode);
        if (failed.Any(s => s is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)) return false;
        throw new CosmosException($"Inbox batch failed: {resp.ErrorMessage}", resp.StatusCode, 0, resp.ActivityId, resp.RequestCharge);
    }
}
