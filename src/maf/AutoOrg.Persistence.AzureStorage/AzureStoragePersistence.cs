using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;

namespace AutoOrg.Persistence.AzureStorage;

public static class AzureStorageClientFactory
{
    public static TableServiceClient CreateTableServiceClient(
        IReadOnlyDictionary<string, string>? options,
        string context,
        TokenCredential? credentialOverride = null)
    {
        if (TryGetOption(options, "connection_string", out var conn))
            return new TableServiceClient(conn);

        var endpoint = ResolveTableEndpoint(options, context);
        return new TableServiceClient(endpoint, credentialOverride ?? CreateCredential(options));
    }

    public static BlobServiceClient CreateBlobServiceClient(
        IReadOnlyDictionary<string, string>? options,
        string context,
        TokenCredential? credentialOverride = null)
    {
        if (TryGetOption(options, "connection_string", out var conn))
            return new BlobServiceClient(conn);

        var endpoint = ResolveBlobEndpoint(options, context);
        return new BlobServiceClient(endpoint, credentialOverride ?? CreateCredential(options));
    }

    public static DefaultAzureCredential CreateCredential(IReadOnlyDictionary<string, string>? options)
    {
        var clientId = GetManagedIdentityClientId(options);
        return clientId is null
            ? new DefaultAzureCredential()
            : new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = clientId });
    }

    public static Uri ResolveTableEndpoint(IReadOnlyDictionary<string, string>? options, string context)
        => ResolveEndpoint(options, "table_endpoint", "table", "Azure Table Storage", context);

    public static Uri ResolveBlobEndpoint(IReadOnlyDictionary<string, string>? options, string context)
        => ResolveEndpoint(options, "blob_endpoint", "blob", "Azure Blob Storage", context);

    internal static string? GetManagedIdentityClientId(IReadOnlyDictionary<string, string>? options)
    {
        if (TryGetOption(options, "managed_identity_client_id", out var clientId))
            return clientId;
        if (TryGetOption(options, "azure_managed_identity_client_id", out var aliasClientId))
            return aliasClientId;
        return null;
    }

    private static Uri ResolveEndpoint(
        IReadOnlyDictionary<string, string>? options,
        string serviceEndpointKey,
        string serviceSubdomain,
        string serviceLabel,
        string context)
    {
        if (TryGetOption(options, serviceEndpointKey, out var specificUrl))
            return ParseAbsoluteHttpUri(specificUrl, serviceEndpointKey, context);

        if (TryGetOption(options, "account_url", out var accountUrl))
            return ParseAbsoluteHttpUri(accountUrl, "account_url", context);

        if (TryGetOption(options, "account_name", out var accountName))
        {
            var normalized = accountName.ToLowerInvariant();
            if (normalized.Length is < 3 or > 24 || !normalized.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9'))
                throw new InvalidOperationException(
                    $"Invalid 'account_name' value '{accountName}' for {context} backend: expected 3-24 lowercase alphanumeric characters.");
            return new Uri($"https://{normalized}.{serviceSubdomain}.core.windows.net");
        }

        throw new InvalidOperationException(
            $"Missing {serviceLabel} configuration for {context} backend: specify 'connection_string', or '{serviceEndpointKey}' / 'account_url' / 'account_name' for Entra ID (DefaultAzureCredential) authentication.");
    }

    private static Uri ParseAbsoluteHttpUri(string raw, string key, string context)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException($"Invalid '{key}' URI '{raw}' for {context} backend: expected an absolute http/https URL.");
        return uri;
    }

    private static bool TryGetOption(IReadOnlyDictionary<string, string>? options, string key, out string value)
    {
        if (options is not null && options.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw.Trim();
            return true;
        }
        value = "";
        return false;
    }
}

public static class AzureStoragePersistence
{
    public static void Register()
    {
        MemoryBackendFactory.Register("azure_blob", (storeName, kind, binding, _, _) =>
        {
            var serviceClient = AzureStorageClientFactory.CreateBlobServiceClient(binding.Options, "azure_blob");
            var container = binding.Options?.GetValueOrDefault("container") ?? SanitizeContainer($"autoorg-{storeName}");
            return new AzureBlobMemoryBackend(storeName, kind, serviceClient, container);
        });

        MemoryBackendFactory.Register("azure_table", (storeName, kind, binding, _, _) =>
        {
            var serviceClient = AzureStorageClientFactory.CreateTableServiceClient(binding.Options, "azure_table");
            var table = binding.Options?.GetValueOrDefault("table") ?? SanitizeTable($"AutoOrgMem{storeName}");
            return new AzureTableMemoryBackend(storeName, kind, serviceClient, table);
        });

        ActorStateStoreFactory.Register("azure_table", (binding, _) =>
        {
            var serviceClient = AzureStorageClientFactory.CreateTableServiceClient(binding.Options, "actors.azure_table");
            var table = binding.Options?.GetValueOrDefault("table") ?? "AutoOrgActors";
            return new AzureTableActorStateStore(serviceClient, table);
        });

        ReminderStoreFactory.Register("azure_table", (binding, _) =>
        {
            var serviceClient = AzureStorageClientFactory.CreateTableServiceClient(binding.Options, "reminders.azure_table");
            var table = binding.Options?.GetValueOrDefault("reminders_table") ?? "AutoOrgReminders";
            return new AzureTableReminderStore(serviceClient, table);
        });

        InboxStoreFactory.Register("azure_table", (binding, _) =>
        {
            var serviceClient = AzureStorageClientFactory.CreateTableServiceClient(binding.Options, "inbox.azure_table");
            var table = binding.Options?.GetValueOrDefault("inbox_table") ?? "AutoOrgInbox";
            return new DocumentInboxStore(new AzureTableInboxDocumentStore(serviceClient, table));
        });

        AgentThreadStoreFactory.Register("azure_table", (binding, _) =>
        {
            var serviceClient = AzureStorageClientFactory.CreateTableServiceClient(binding.Options, "threads.azure_table");
            var table = binding.Options?.GetValueOrDefault("table") ?? "AutoOrgThreads";
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
            return new AzureTableAgentThreadStore(serviceClient, table, ttl);
        });

        FileStoreFactory.Register("azure_blob", (binding, _) =>
        {
            var serviceClient = AzureStorageClientFactory.CreateBlobServiceClient(binding.Options, "files.azure_blob");
            var container = binding.Options?.GetValueOrDefault("container") ?? "autoorg-files";
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
            return new AzureBlobFileStore(serviceClient, SanitizeContainer(container), binding.MaxBytes, binding.MaxModelBytes, ttl, binding.AllowedMediaTypes);
        });
    }

    private static string SanitizeContainer(string raw)
    {
        var clean = new string(raw.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        while (clean.Contains("--", StringComparison.Ordinal)) clean = clean.Replace("--", "-", StringComparison.Ordinal);
        return clean.Length < 3 ? "autoorg-store" : (clean.Length > 63 ? clean[..63].TrimEnd('-') : clean);
    }

    private static string SanitizeTable(string raw)
    {
        var clean = new string(raw.Where(char.IsLetterOrDigit).ToArray());
        if (clean.Length == 0 || !char.IsLetter(clean[0])) clean = "T" + clean;
        return clean.Length > 63 ? clean[..63] : clean;
    }
}

public sealed class AzureBlobMemoryBackend : IMemoryStoreBackend
{
    private readonly BlobContainerClient _container;
    private readonly string _entries;
    private readonly string _staging;

    public string StoreName { get; }
    public MemoryKind Kind { get; }
    public string BackendDescription => $"azure_blob ({_container.Name})";
    public string Capabilities => "durable namespaced blobs; quarantined proposals; retry-idempotent canonical-first promotion; single-writer curation";

    public AzureBlobMemoryBackend(string storeName, MemoryKind kind, string connectionString, string containerName)
        : this(storeName, kind, new BlobContainerClient(connectionString, containerName)) { }

    public AzureBlobMemoryBackend(string storeName, MemoryKind kind, Uri blobServiceUri, TokenCredential credential, string containerName)
        : this(storeName, kind, new BlobServiceClient(blobServiceUri, credential), containerName) { }

    public AzureBlobMemoryBackend(string storeName, MemoryKind kind, BlobServiceClient serviceClient, string containerName)
        : this(storeName, kind, serviceClient.GetBlobContainerClient(containerName)) { }

    private AzureBlobMemoryBackend(string storeName, MemoryKind kind, BlobContainerClient container)
    {
        StoreName = storeName;
        Kind = kind;
        var prefix = $"stores/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storeName))).ToLowerInvariant()}/";
        _entries = prefix + "entries/";
        _staging = prefix + "staged/";
        _container = container;
        _container.CreateIfNotExists();
    }

    public IReadOnlyList<string> ReadAll()
    {
        var items = new List<string>();
        foreach (var blob in _container.GetBlobs(prefix: _entries))
        {
            var content = ReadEntry(blob.Name);
            var shortName = blob.Name[_entries.Length..];
            items.Add(Kind == MemoryKind.Artifact ? $"[{shortName}] {content}" : content);
        }
        return items;
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        if (topK <= 0) return [];
        if (Kind == MemoryKind.Kv)
        {
            try { return [ReadEntry($"{_entries}{AzureTableMemoryBackend.EncodeKey(queryText.Trim())}.txt")]; }
            catch (RequestFailedException ex) when (ex.Status == 404) { }
        }
        return ReadAll().OrderByDescending(c => LexicalSimilarity.Score(queryText, c)).Take(topK).ToList();
    }

    private string ReadEntry(string blobName)
    {
        var content = _container.GetBlobClient(blobName).DownloadContent().Value.Content.ToString();
        if (Kind != MemoryKind.Kv) return content;
        using var entry = JsonDocument.Parse(content);
        return $"{entry.RootElement.GetProperty("key").GetString()}={entry.RootElement.GetProperty("content").GetString()}";
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        string blobName;
        if (Kind == MemoryKind.Artifact)
        {
            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
            blobName = $"{_entries}{sha}.txt";
        }
        else
        {
            var safe = key is null ? $"entry-{Guid.NewGuid():N}" : AzureTableMemoryBackend.EncodeKey(key);
            blobName = $"{_entries}{safe}.txt";
            if (Kind == MemoryKind.Kv)
                content = JsonSerializer.Serialize(new { key = key ?? safe, content, author });
        }

        _container.GetBlobClient(blobName).Upload(BinaryData.FromString(content), overwrite: true);
    }

    public void Propose(string content, string author)
    {
        var name = $"{_staging}{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}.json";
        var payload = JsonSerializer.Serialize(new { ProposedBy = author, Entry = content });
        _container.GetBlobClient(name).Upload(BinaryData.FromString(payload), overwrite: true);
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
        => ListStagedWithIds().Select(x => (x.Author, x.Entry)).ToList();

    private List<(string BlobName, string Author, string Entry)> ListStagedWithIds()
    {
        var list = new List<(string, string, string)>();
        foreach (var blob in _container.GetBlobs(prefix: _staging))
        {
            var raw = _container.GetBlobClient(blob.Name).DownloadContent().Value.Content.ToString();
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var author = root.TryGetProperty("ProposedBy", out var a1) ? a1.GetString() ?? ""
                : (root.TryGetProperty("author", out var a2) ? a2.GetString() ?? "" : "");
            var entry = root.TryGetProperty("Entry", out var e1) ? e1.GetString() ?? ""
                : (root.TryGetProperty("entry", out var e2) ? e2.GetString() ?? "" : "");
            list.Add((blob.Name, author, entry));
        }
        return list;
    }

    public void ClearStaged()
    {
        foreach (var blob in _container.GetBlobs(prefix: _staging))
            _container.DeleteBlobIfExists(blob.Name);
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        var pending = ListStagedWithIds();
        int promoted = 0;
        foreach (var (blobName, author, entry) in pending)
        {
            if (filter is null || filter(entry))
            {
                WriteOrAppend(PromotionKey(blobName), entry, author);
                promoted++;
            }
            _container.DeleteBlobIfExists(blobName);
        }
        return promoted;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        var pending = ListStagedWithIds();
        if (index < 0 || index >= pending.Count) return 0;
        var (blobName, author, entry) = pending[index];
        if (promote) WriteOrAppend(PromotionKey(blobName), entry, author);
        _container.DeleteBlobIfExists(blobName);
        return promote ? 1 : 0;
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        var pending = ListStagedWithIds();
        var matchIdx = pending.FindIndex(p => string.Equals(p.Entry, entry, StringComparison.Ordinal));
        var author = matchIdx >= 0 ? pending[matchIdx].Author : curator;
        WriteOrAppend(matchIdx >= 0 ? PromotionKey(pending[matchIdx].BlobName) : null, entry, author);
        if (matchIdx >= 0) _container.DeleteBlobIfExists(pending[matchIdx].BlobName);
        return 1;
    }

    private static string PromotionKey(string blobName)
        => "curated_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blobName))).ToLowerInvariant();

}

public sealed class AzureTableMemoryBackend : IMemoryStoreBackend
{
    private readonly TableClient _table;
    private readonly string _partition;

    public string StoreName { get; }
    public MemoryKind Kind { get; }
    public string BackendDescription => $"azure_table ({_table.Name})";
    public string Capabilities => "durable Table entities; quarantined proposals; retry-idempotent canonical-first promotion; single-writer curation";

    public AzureTableMemoryBackend(string storeName, MemoryKind kind, string connectionString, string tableName)
        : this(storeName, kind, new TableClient(connectionString, tableName)) { }

    public AzureTableMemoryBackend(string storeName, MemoryKind kind, Uri tableServiceUri, TokenCredential credential, string tableName)
        : this(storeName, kind, new TableServiceClient(tableServiceUri, credential), tableName) { }

    public AzureTableMemoryBackend(string storeName, MemoryKind kind, TableServiceClient serviceClient, string tableName)
        : this(storeName, kind, serviceClient.GetTableClient(tableName)) { }

    private AzureTableMemoryBackend(string storeName, MemoryKind kind, TableClient table)
    {
        StoreName = storeName;
        Kind = kind;
        _partition = EncodeKey(storeName);
        _table = table;
        _table.CreateIfNotExists();
    }

    public IReadOnlyList<string> ReadAll()
    {
        var results = new List<string>();
        foreach (var e in _table.Query<TableEntity>(x => x.PartitionKey == _partition))
        {
            var val = e.GetString("Content") ?? "";
            var origKey = e.GetString("OrigKey");
            results.Add(Kind == MemoryKind.Kv && !string.IsNullOrEmpty(origKey) ? $"{origKey}={val}" : val);
        }
        return results;
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        if (topK <= 0) return [];
        if (Kind == MemoryKind.Kv && !string.IsNullOrWhiteSpace(queryText))
        {
            var exact = _table.GetEntityIfExists<TableEntity>(_partition, EncodeKey(queryText.Trim()));
            if (exact.HasValue) return [$"{queryText.Trim()}={exact.Value!.GetString("Content")}"];
        }
        return ReadAll().OrderByDescending(c => LexicalSimilarity.Score(queryText, c)).Take(topK).ToList();
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        var rowKey = !string.IsNullOrWhiteSpace(key)
            ? EncodeKey(key)
            : $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():D19}_{Guid.NewGuid():N}"[..32];
        var entity = new TableEntity(_partition, rowKey)
        {
            ["OrigKey"] = key ?? rowKey,
            ["Content"] = content,
            ["Author"] = author,
            ["UpdatedUtc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        _table.UpsertEntity(entity, TableUpdateMode.Replace);
    }

    public void Propose(string content, string author)
    {
        var entity = new TableEntity($"{_partition}_staged", $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():D19}_{Guid.NewGuid():N}"[..32])
        {
            ["Content"] = content,
            ["Author"] = author
        };
        _table.UpsertEntity(entity, TableUpdateMode.Replace);
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
        => _table.Query<TableEntity>(x => x.PartitionKey == $"{_partition}_staged")
            .Select(e => (e.GetString("Author") ?? "", e.GetString("Content") ?? ""))
            .ToList();

    public void ClearStaged()
    {
        foreach (var e in _table.Query<TableEntity>(x => x.PartitionKey == $"{_partition}_staged"))
            _table.DeleteEntity(e.PartitionKey, e.RowKey);
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        var pending = _table.Query<TableEntity>(x => x.PartitionKey == $"{_partition}_staged").ToList();
        int promoted = 0;
        foreach (var e in pending)
        {
            var author = e.GetString("Author") ?? "";
            var entry = e.GetString("Content") ?? "";
            if (filter is null || filter(entry))
            {
                WriteOrAppend("proposal_" + e.RowKey, entry, author);
                promoted++;
            }
            _table.DeleteEntity(e.PartitionKey, e.RowKey);
        }
        return promoted;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        var pending = _table.Query<TableEntity>(x => x.PartitionKey == $"{_partition}_staged").ToList();
        if (index < 0 || index >= pending.Count) return 0;
        var target = pending[index];
        if (promote) WriteOrAppend("proposal_" + target.RowKey, target.GetString("Content") ?? "", target.GetString("Author") ?? "");
        _table.DeleteEntity(target.PartitionKey, target.RowKey);
        return promote ? 1 : 0;
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        var pending = _table.Query<TableEntity>(x => x.PartitionKey == $"{_partition}_staged").ToList();
        var match = pending.FirstOrDefault(e => string.Equals(e.GetString("Content"), entry, StringComparison.Ordinal));
        var author = match?.GetString("Author") ?? curator;
        WriteOrAppend(match is null ? null : "proposal_" + match.RowKey, entry, author);
        if (match is not null) _table.DeleteEntity(match.PartitionKey, match.RowKey);
        return 1;
    }

    internal static string EncodeKey(string raw)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        var prefix = new string(raw.Select(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' ? c : '_').ToArray());
        if (prefix.Length > 40) prefix = prefix[..40];
        return $"{prefix}_{hash}";
    }
}

public sealed class AzureTableActorStateStore : IActorStateStore
{
    private readonly TableClient _table;
    private readonly ConditionalBatchLeases _leases;
    public bool IsDistributed => false;
    public string Capabilities => "durable Azure Table; conditional atomic record mutation; ETag-conditional outbox leases; single-writer turns; at-least-once delivery";

    public AzureTableActorStateStore(string connectionString, string tableName = "AutoOrgActors")
        : this(new TableClient(connectionString, tableName)) { }

    public AzureTableActorStateStore(Uri tableServiceUri, TokenCredential credential, string tableName = "AutoOrgActors")
        : this(new TableServiceClient(tableServiceUri, credential), tableName) { }

    public AzureTableActorStateStore(TableServiceClient serviceClient, string tableName = "AutoOrgActors")
        : this(serviceClient.GetTableClient(tableName)) { }

    private AzureTableActorStateStore(TableClient table)
    {
        _table = table;
        _table.CreateIfNotExists();
        _leases = new ConditionalBatchLeases(new AzureTableBatchLeaseRecords(_table));
    }

    public Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default)
    {
        var results = new List<ActorPersistedEntry>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(cancellationToken: ct))
        {
            var payload = entity.GetString("PayloadJson");
            if (string.IsNullOrWhiteSpace(payload)) continue;
            var entry = ActorStateCodec.DeserializeEntry(payload, actors);
            if (entry is not null) results.Add(entry);
        }
        return results;
    }

    public async Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        var entity = await _table.GetEntityIfExistsAsync<TableEntity>(
            AzureTableMemoryBackend.EncodeKey(actorName), AzureTableMemoryBackend.EncodeKey(key), cancellationToken: ct);
        return entity.HasValue ? ActorStateCodec.DeserializeEntry(entity.Value!.GetString("PayloadJson")!, actor) : null;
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
        var pk = AzureTableMemoryBackend.EncodeKey(actorName);
        var rk = AzureTableMemoryBackend.EncodeKey(key);
        while (true)
        {
            var current = await _table.GetEntityIfExistsAsync<TableEntity>(pk, rk, cancellationToken: ct);
            var payload = mutation(current.HasValue ? current.Value!.GetString("PayloadJson") : null);
            if (payload is null) return;
            var entity = new TableEntity(pk, rk) { ["PayloadJson"] = payload };
            try
            {
                if (current.HasValue)
                    await _table.UpdateEntityAsync(entity, current.Value!.ETag, TableUpdateMode.Replace, ct);
                else
                    await _table.AddEntityAsync(entity, ct);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 412 || (!current.HasValue && ex.Status == 409)) { }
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
        string actorName, string key, string batchId, string error, int maxAttempts, bool permanent = false, CancellationToken ct = default)
    {
        ActorDeliveryBatch? updated = null;
        await MutateAsync(actorName, key, raw => raw is null ? null : ActorStateCodec.RecordBatchFailure(raw, batchId, error, maxAttempts, permanent, out updated), ct).ConfigureAwait(false);
        if (updated?.Dead == true)
            await _leases.ForgetAsync(actorName, key, batchId, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<bool> RequeueDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        bool requeued = false;
        await MutateAsync(actorName, key, raw => raw is null ? null : ActorStateCodec.RequeueDeadBatch(raw, batchId, out requeued), ct).ConfigureAwait(false);
        return requeued;
    }

    public async Task<bool> DiscardDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        bool discarded = false;
        await MutateAsync(actorName, key, raw => raw is null ? null : ActorStateCodec.DiscardDeadBatch(raw, batchId, out discarded), ct).ConfigureAwait(false);
        if (discarded)
            await _leases.ForgetAsync(actorName, key, batchId, ct).ConfigureAwait(false);
        return discarded;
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
        string actorName, string key, string batchId, string owner, string error, int maxAttempts, bool permanent, CancellationToken ct = default)
    {
        ActorDeliveryBatch? updated = null;
        var committed = await MutateClaimedAsync(actorName, key, batchId, owner,
            raw => ActorStateCodec.RecordBatchFailure(raw, batchId, error, maxAttempts, permanent, out updated), false, ct).ConfigureAwait(false);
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
        var pk = AzureTableMemoryBackend.EncodeKey(actorName);
        var rk = AzureTableMemoryBackend.EncodeKey(key);
        for (int attempt = 0; attempt < 32; attempt++)
        {
            var claim = await _leases.ReadAsync(actorName, key, batchId, ct).ConfigureAwait(false);
            if (claim is null || claim.Owner != owner || claim.Until <= DateTimeOffset.UtcNow)
                return false;
            var current = await _table.GetEntityIfExistsAsync<TableEntity>(pk, rk, cancellationToken: ct).ConfigureAwait(false);
            if (!current.HasValue) return false;

            var nextPayload = mutate(current.Value!.GetString("PayloadJson") ?? "");
            if (nextPayload is null) return false;

            // Atomically condition the batch mutation on both the live claim ETag and actor entity ETag in the same partition.
            var claimEntity = AzureTableBatchLeaseRecords.CreateEntity(actorName, key, batchId, claim.Owner, claim.Until);
            var actorEntity = new TableEntity(pk, rk) { ["PayloadJson"] = nextPayload };
            try
            {
                await _table.SubmitTransactionAsync(
                [
                    new TableTransactionAction(removeClaim ? TableTransactionActionType.Delete : TableTransactionActionType.UpdateReplace,
                        claimEntity, new ETag(claim.ETag)),
                    new TableTransactionAction(TableTransactionActionType.UpdateReplace, actorEntity, current.Value.ETag),
                ], ct).ConfigureAwait(false);
                return true;
            }
            catch (TableTransactionFailedException ex) when (ex.Status is 412 or 404) { }
            catch (RequestFailedException ex) when (ex.Status is 412 or 404) { }
        }
        return false;
    }

    public async Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        long count = 0;
        DateTimeOffset? oldest = null;
        await foreach (var entity in _table.QueryAsync<TableEntity>(select: ["PayloadJson"], cancellationToken: ct))
        {
            var payload = entity.GetString("PayloadJson");
            if (string.IsNullOrWhiteSpace(payload)) continue;
            ActorStateCodec.AccumulatePendingBatchStats(payload, actorPrefix, ref count, ref oldest);
        }
        double age = oldest is { } o ? Math.Max(0, (DateTimeOffset.UtcNow - o).TotalSeconds) : 0;
        return new OutboxBacklogStats(count, age);
    }
}

/// <summary>
/// Outbox lease entities stored in the actor table under the actor's partition. Their row keys contain <c>~</c>,
/// which <see cref="AzureTableMemoryBackend.EncodeKey"/> never produces, and they carry no <c>PayloadJson</c>,
/// so actor scans skip them.
/// </summary>
internal sealed class AzureTableBatchLeaseRecords(TableClient table) : IBatchLeaseRecords
{
    internal static TableEntity CreateEntity(string actorName, string key, string batchId, string owner, DateTimeOffset until)
        => Entity(actorName, key, batchId, owner, until);

    private static (string Pk, string Rk) Keys(string actorName, string key, string batchId)
        => (AzureTableMemoryBackend.EncodeKey(actorName),
            AzureTableMemoryBackend.EncodeKey(key) + "~outbox-claim~" + AzureTableMemoryBackend.EncodeKey(batchId));

    public async Task<BatchLeaseRecord?> ReadAsync(string actorName, string key, string batchId, CancellationToken ct)
    {
        var (pk, rk) = Keys(actorName, key, batchId);
        var entity = await table.GetEntityIfExistsAsync<TableEntity>(pk, rk, cancellationToken: ct).ConfigureAwait(false);
        if (!entity.HasValue) return null;
        return new BatchLeaseRecord(
            entity.Value!.GetString("ClaimedBy") ?? "",
            DateTimeOffset.FromUnixTimeMilliseconds(entity.Value.GetInt64("ClaimedUntilMs") ?? 0),
            entity.Value.ETag.ToString());
    }

    public async Task<bool> TryCreateAsync(string actorName, string key, string batchId, string owner, DateTimeOffset until, CancellationToken ct)
    {
        try
        {
            await table.AddEntityAsync(Entity(actorName, key, batchId, owner, until), ct).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409) { return false; }
    }

    public async Task<bool> TryReplaceAsync(string actorName, string key, string batchId, string owner, DateTimeOffset until, string etag, CancellationToken ct)
    {
        try
        {
            await table.UpdateEntityAsync(Entity(actorName, key, batchId, owner, until), new ETag(etag), TableUpdateMode.Replace, ct).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 412 or 404) { return false; }
    }

    public async Task DeleteAsync(string actorName, string key, string batchId, string? etag, CancellationToken ct)
    {
        var (pk, rk) = Keys(actorName, key, batchId);
        try
        {
            await table.DeleteEntityAsync(pk, rk, etag is null ? ETag.All : new ETag(etag), ct).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status is 412 or 404) { }
    }

    private static TableEntity Entity(string actorName, string key, string batchId, string owner, DateTimeOffset until)
    {
        var (pk, rk) = Keys(actorName, key, batchId);
        return new TableEntity(pk, rk) { ["ClaimedBy"] = owner, ["ClaimedUntilMs"] = until.ToUnixTimeMilliseconds() };
    }
}

public sealed class AzureTableAgentThreadStore : IAgentThreadStore
{
    private readonly TableClient _table;
    private readonly TimeSpan? _ttl;

    public string BackendDescription => _ttl is { } t ? $"azure_table ({_table.Name}, ttl={t.TotalHours:0.##}h)" : $"azure_table ({_table.Name})";
    public string Capabilities => "durable framework-specific session JSON; no distributed turn coordination; application TTL";

    public AzureTableAgentThreadStore(string connectionString, string tableName = "AutoOrgThreads", TimeSpan? ttl = null)
        : this(new TableClient(connectionString, tableName), ttl) { }

    public AzureTableAgentThreadStore(Uri tableServiceUri, TokenCredential credential, string tableName = "AutoOrgThreads", TimeSpan? ttl = null)
        : this(new TableServiceClient(tableServiceUri, credential), tableName, ttl) { }

    public AzureTableAgentThreadStore(TableServiceClient serviceClient, string tableName = "AutoOrgThreads", TimeSpan? ttl = null)
        : this(serviceClient.GetTableClient(tableName), ttl) { }

    private AzureTableAgentThreadStore(TableClient table, TimeSpan? ttl)
    {
        _ttl = ttl;
        _table = table;
        _table.CreateIfNotExists();
    }

    public async Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        try
        {
            var resp = await _table.GetEntityAsync<TableEntity>(
                AzureTableMemoryBackend.EncodeKey(agentName),
                AzureTableMemoryBackend.EncodeKey(threadKey),
                cancellationToken: ct).ConfigureAwait(false);
            var e = resp.Value;
            if (_ttl is { } ttl && DateTimeOffset.TryParse(e.GetString("SavedAtUtc"), out var savedAt) && DateTimeOffset.UtcNow - savedAt > ttl)
            {
                await DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
                return null;
            }
            var json = e.GetString("SessionJson");
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        var entity = new TableEntity(
            AzureTableMemoryBackend.EncodeKey(agentName),
            AzureTableMemoryBackend.EncodeKey(threadKey))
        {
            ["ThreadKey"] = threadKey,
            ["SessionJson"] = serializedSession.GetRawText(),
            ["SavedAtUtc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
    }

    public IReadOnlyList<string> ListThreadKeys(string agentName)
    {
        var pk = AzureTableMemoryBackend.EncodeKey(agentName);
        var now = DateTimeOffset.UtcNow;
        var keys = new List<string>();
        foreach (var e in _table.Query<TableEntity>(x => x.PartitionKey == pk))
        {
            if (_ttl is { } ttl && DateTimeOffset.TryParse(e.GetString("SavedAtUtc"), out var savedAt) && now - savedAt > ttl)
                continue;
            keys.Add(e.GetString("ThreadKey") ?? e.RowKey);
        }
        return keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    public async Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        try
        {
            await _table.DeleteEntityAsync(
                AzureTableMemoryBackend.EncodeKey(agentName),
                AzureTableMemoryBackend.EncodeKey(threadKey),
                cancellationToken: ct).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }
}

/// <summary>
/// Azure Table Storage durable reminder store with ETag optimistic-concurrency claims (HTTP 412 prevents double-fire
/// across concurrent pods), exact-deadline `PeekNextDueAsync`, and local instant wakeup on `ScheduleAsync`.
/// </summary>
public sealed class AzureTableReminderStore : IReminderStore
{
    private readonly TableClient _table;
    private readonly object _lock = new();
    private readonly List<Action<DateTimeOffset?>> _wakeupListeners = [];

    public TimeSpan SafetyReconcileInterval => TimeSpan.FromSeconds(2);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    public AzureTableReminderStore(string connectionString, string tableName = "AutoOrgReminders")
        : this(new TableClient(connectionString, tableName)) { }

    public AzureTableReminderStore(Uri tableServiceUri, TokenCredential credential, string tableName = "AutoOrgReminders")
        : this(new TableServiceClient(tableServiceUri, credential), tableName) { }

    public AzureTableReminderStore(TableServiceClient serviceClient, string tableName = "AutoOrgReminders")
        : this(serviceClient.GetTableClient(tableName)) { }

    private AzureTableReminderStore(TableClient table)
    {
        _table = table;
        _table.CreateIfNotExists();
    }

    private static string RowKeyFor(string key, string reminderName)
        => AzureTableMemoryBackend.EncodeKey($"{key}\x1F{reminderName}");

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
        var entity = new TableEntity(AzureTableMemoryBackend.EncodeKey(actorName), RowKeyFor(key, reminderName))
        {
            ["ActorName"] = actorName,
            ["ActorKey"] = key,
            ["ReminderName"] = reminderName,
            ["CorrelationId"] = correlationId,
            ["ScheduleId"] = Guid.NewGuid().ToString("N")[..8],
            ["NextDueEpochMs"] = dueAt.ToUnixTimeMilliseconds(),
            ["PeriodMs"] = every is { } ev && ev > TimeSpan.Zero ? (long)ev.TotalMilliseconds : 0L,
            ["TickSeq"] = 0L
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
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
            await _table.DeleteEntityAsync(
                AzureTableMemoryBackend.EncodeKey(actorName),
                RowKeyFor(key, reminderName),
                cancellationToken: ct).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }

    public async Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        DateTimeOffset? earliest = null;
        await foreach (var e in _table.QueryAsync<TableEntity>(cancellationToken: ct).ConfigureAwait(false))
        {
            var actorName = e.GetString("ActorName") ?? "";
            if (actorPrefix is not null && !actorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
            var ms = e.GetInt64("NextDueEpochMs") ?? 0L;
            if (ms <= 0) continue;
            var due = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            if (earliest is null || due < earliest.Value) earliest = due;
        }
        return earliest;
    }

    public async Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();
        var claimed = new List<DueReminderTick>();
        await foreach (var e in _table.QueryAsync<TableEntity>(filter: $"NextDueEpochMs le {nowMs}L", cancellationToken: ct).ConfigureAwait(false))
        {
            var actorName = e.GetString("ActorName") ?? "";
            if (actorPrefix is not null && !actorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
            var key = e.GetString("ActorKey") ?? "";
            var rName = e.GetString("ReminderName") ?? "";
            var corr = e.GetString("CorrelationId") ?? key;
            var schedId = e.GetString("ScheduleId") ?? "";
            long periodMs = e.GetInt64("PeriodMs") ?? 0L;
            long nextSeq = (e.GetInt64("TickSeq") ?? 0L) + 1;

            try
            {
                e["NextDueEpochMs"] = (now + LeaseDuration).ToUnixTimeMilliseconds();
                await _table.UpdateEntityAsync(e, e.ETag, TableUpdateMode.Replace, ct).ConfigureAwait(false);
                claimed.Add(new DueReminderTick(actorName, key, rName, corr, nextSeq, schedId,
                    DateTimeOffset.FromUnixTimeMilliseconds(nowMs), periodMs > 0 ? TimeSpan.FromMilliseconds(periodMs) : null));
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                // Another pod won the optimistic ETag claim — skip cleanly
            }
        }
        return claimed;
    }

    public async Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
    {
        var current = await _table.GetEntityIfExistsAsync<TableEntity>(
            AzureTableMemoryBackend.EncodeKey(tick.ActorName), RowKeyFor(tick.Key, tick.ReminderName),
            cancellationToken: ct).ConfigureAwait(false);
        if (!current.HasValue) return;
        var e = current.Value!;
        if ((e.GetString("ScheduleId") ?? "") != tick.ScheduleId || (e.GetInt64("TickSeq") ?? 0L) != tick.TickSeq - 1)
            return;
        try
        {
            if (tick.Period is { } period)
            {
                e["TickSeq"] = tick.TickSeq;
                e["NextDueEpochMs"] = (tick.ClaimedAt + period).ToUnixTimeMilliseconds();
                await _table.UpdateEntityAsync(e, e.ETag, TableUpdateMode.Replace, ct).ConfigureAwait(false);
            }
            else
                await _table.DeleteEntityAsync(e.PartitionKey, e.RowKey, e.ETag, ct).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412) { }
    }

    public async Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var list = new List<ScheduledReminderInfo>();
        await foreach (var e in _table.QueryAsync<TableEntity>(cancellationToken: ct).ConfigureAwait(false))
        {
            var actorName = e.GetString("ActorName") ?? "";
            if (actorPrefix is not null && !actorName.StartsWith(actorPrefix, StringComparison.Ordinal)) continue;
            long periodMs = e.GetInt64("PeriodMs") ?? 0L;
            list.Add(new ScheduledReminderInfo(
                actorName,
                e.GetString("ActorKey") ?? "",
                e.GetString("ReminderName") ?? "",
                e.GetString("CorrelationId") ?? "",
                DateTimeOffset.FromUnixTimeMilliseconds(e.GetInt64("NextDueEpochMs") ?? 0L),
                periodMs > 0 ? TimeSpan.FromMilliseconds(periodMs) : null,
                e.GetInt64("TickSeq") ?? 0L));
        }
        return list.OrderBy(x => x.NextDueAt).ToList();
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
/// <see cref="IInboxDocumentStore"/> on one Azure Table (default <c>AutoOrgInbox</c>): partition key and row key are the
/// document's partition and id, fields are entity properties (<c>long</c> as <c>Edm.Int64</c>), and strings longer than
/// 30,000 UTF-16 code units (never split inside a surrogate pair) continue in <c>{field}__1</c>, <c>{field}__2</c>, … properties. Batches are entity group transactions.
/// </summary>
public sealed class AzureTableInboxDocumentStore : IInboxDocumentStore
{
    private const int ChunkChars = 30_000;
    private readonly TableClient _table;

    public AzureTableInboxDocumentStore(string connectionString, string tableName = "AutoOrgInbox")
        : this(new TableClient(connectionString, tableName)) { }

    public AzureTableInboxDocumentStore(Uri tableServiceUri, TokenCredential credential, string tableName = "AutoOrgInbox")
        : this(new TableServiceClient(tableServiceUri, credential), tableName) { }

    public AzureTableInboxDocumentStore(TableServiceClient serviceClient, string tableName = "AutoOrgInbox")
        : this(serviceClient.GetTableClient(tableName)) { }

    private AzureTableInboxDocumentStore(TableClient table)
    {
        _table = table;
        _table.CreateIfNotExists();
    }

    private static TableEntity ToEntity(string pk, string id, IReadOnlyDictionary<string, object?> fields)
    {
        var e = new TableEntity(pk, id);
        foreach (var (k, v) in fields)
        {
            switch (v)
            {
                case null:
                    break;
                case string s when s.Length > ChunkChars:
                    var parts = DocumentInboxStore.SplitUtf16(s, ChunkChars);
                    for (var n = 0; n < parts.Count; n++)
                        e[n == 0 ? k : $"{k}__{n}"] = parts[n];
                    break;
                case int i:
                    e[k] = (long)i;
                    break;
                default:
                    e[k] = v;
                    break;
            }
        }
        return e;
    }

    private static InboxDocument FromEntity(TableEntity e)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in e)
        {
            if (k is "PartitionKey" or "RowKey" or "Timestamp" or "odata.etag" || k.Contains("__", StringComparison.Ordinal)) continue;
            fields[k] = v switch
            {
                int i => (long)i,
                string s => Joined(e, k, s),
                _ => v
            };
        }
        return new InboxDocument(e.PartitionKey, e.RowKey, fields, e.ETag.ToString());
    }

    private static string Joined(TableEntity e, string field, string first)
    {
        if (!e.ContainsKey($"{field}__1")) return first;
        var sb = new StringBuilder(first);
        for (var n = 1; e.TryGetValue($"{field}__{n}", out var part) && part is string s; n++) sb.Append(s);
        return sb.ToString();
    }

    private static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string Literal(object v) => v switch
    {
        string s => Quote(s),
        long l => $"{l}L",
        int i => $"{i}L",
        bool b => b ? "true" : "false",
        _ => throw new ArgumentOutOfRangeException(nameof(v), v, null)
    };

    internal static string? Filter(InboxDocumentQuery q)
    {
        var clauses = new List<string>();
        if (q.Pk is not null) clauses.Add($"PartitionKey eq {Quote(q.Pk)}");
        if (q.PkPrefix is { Length: > 0 } prefix)
            clauses.Add($"PartitionKey ge {Quote(prefix)} and PartitionKey lt {Quote(prefix[..^1] + (char)(prefix[^1] + 1))}");
        if (q.IdFrom is not null) clauses.Add($"RowKey ge {Quote(q.IdFrom)}");
        if (q.IdTo is not null) clauses.Add($"RowKey lt {Quote(q.IdTo)}");
        foreach (var f in q.Filters ?? [])
            clauses.Add(f.Op == "in"
                ? "(" + string.Join(" or ", ((string[])f.Value).Select(v => $"{f.Field} eq {Quote(v)}")) + ")"
                : $"{f.Field} {f.Op} {Literal(f.Value)}");
        return clauses.Count == 0 ? null : string.Join(" and ", clauses);
    }

    public async Task<InboxDocument?> ReadAsync(string pk, string id, CancellationToken ct = default)
    {
        var resp = await _table.GetEntityIfExistsAsync<TableEntity>(pk, id, cancellationToken: ct).ConfigureAwait(false);
        return resp.HasValue ? FromEntity(resp.Value!) : null;
    }

    public async Task<IReadOnlyList<InboxDocument>> QueryAsync(InboxDocumentQuery query, CancellationToken ct = default)
    {
        var list = new List<InboxDocument>();
        await foreach (var e in _table.QueryAsync<TableEntity>(Filter(query), maxPerPage: query.Take is { } t ? Math.Min(t, 1000) : null, cancellationToken: ct).ConfigureAwait(false))
        {
            list.Add(FromEntity(e));
            if (query.Take is { } take && list.Count >= take) break;
        }
        return list;
    }

    public async Task<bool> TryBatchAsync(string pk, IReadOnlyList<InboxDocumentOp> ops, CancellationToken ct = default)
    {
        var actions = ops.Select(op => op.Kind switch
        {
            InboxDocumentOpKind.Create => new TableTransactionAction(TableTransactionActionType.Add, ToEntity(pk, op.Id, op.Fields!)),
            InboxDocumentOpKind.Replace => new TableTransactionAction(TableTransactionActionType.UpdateReplace, ToEntity(pk, op.Id, op.Fields!),
                op.ETag is null ? ETag.All : new ETag(op.ETag)),
            InboxDocumentOpKind.Upsert => new TableTransactionAction(TableTransactionActionType.UpsertReplace, ToEntity(pk, op.Id, op.Fields!)),
            _ => new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity(pk, op.Id), op.ETag is null ? ETag.All : new ETag(op.ETag))
        }).ToList();
        try
        {
            await _table.SubmitTransactionAsync(actions, ct).ConfigureAwait(false);
            return true;
        }
        catch (TableTransactionFailedException ex) when (ex.Status is 404 or 409 or 412)
        {
            return false;
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
        {
            return false;
        }
    }
}

/// <summary>
/// Azure Blob Storage implementation of <see cref="IFileStore"/> for `.aorg` <c>File</c> fields.
/// Stores file bytes as `<scopeHash>/<fileId>.bin` and metadata as `<scopeHash>/<fileId>.json`.
/// </summary>
public sealed class AzureBlobFileStore : IFileStore
{
    private sealed record StoredMeta(OrgFile Descriptor, DateTimeOffset StoredAtUtc);

    private readonly BlobContainerClient _container;
    private readonly long _maxBytes;
    private readonly long _maxModelBytes;
    private readonly TimeSpan? _ttl;
    private readonly IReadOnlyList<string>? _allowedMediaTypes;

    public string BackendDescription => $"azure_blob ({_container.Name})";
    public long MaxBytes => _maxBytes;
    public long MaxModelBytes => _maxModelBytes;
    public IReadOnlyList<string>? AllowedMediaTypes => _allowedMediaTypes;

    public AzureBlobFileStore(
        string connectionString,
        string containerName = "autoorg-files",
        long maxBytes = FileStoreGuards.DefaultMaxBytes,
        long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null)
        : this(new BlobContainerClient(connectionString, containerName), maxBytes, maxModelBytes, ttl, allowedMediaTypes) { }

    public AzureBlobFileStore(
        Uri blobServiceUri,
        TokenCredential credential,
        string containerName = "autoorg-files",
        long maxBytes = FileStoreGuards.DefaultMaxBytes,
        long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null)
        : this(new BlobServiceClient(blobServiceUri, credential), containerName, maxBytes, maxModelBytes, ttl, allowedMediaTypes) { }

    public AzureBlobFileStore(
        BlobServiceClient serviceClient,
        string containerName = "autoorg-files",
        long maxBytes = FileStoreGuards.DefaultMaxBytes,
        long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null)
        : this(serviceClient.GetBlobContainerClient(containerName), maxBytes, maxModelBytes, ttl, allowedMediaTypes) { }

    private AzureBlobFileStore(
        BlobContainerClient container,
        long maxBytes,
        long maxModelBytes,
        TimeSpan? ttl,
        IReadOnlyList<string>? allowedMediaTypes)
    {
        _container = container;
        _container.CreateIfNotExists();
        _maxBytes = maxBytes;
        _maxModelBytes = maxModelBytes;
        _ttl = ttl;
        _allowedMediaTypes = allowedMediaTypes;
    }

    private static (string DataBlob, string MetaBlob) BlobNames(string scope, string fileId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))).ToLowerInvariant()[..24];
        return ($"{hash}/{fileId}.bin", $"{hash}/{fileId}.json");
    }

    public async Task<OrgFile> PutAsync(string scope, Stream content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, _allowedMediaTypes);
        var (bytes, sha) = await FileStoreGuards.ReadBoundedAndHashAsync(content, _maxBytes, ct).ConfigureAwait(false);
        return await UploadAsync(sc, bytes, sha, mt, filename, ct).ConfigureAwait(false);
    }

    public async Task<OrgFile> PutBytesAsync(string scope, ReadOnlyMemory<byte> content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, _allowedMediaTypes);
        if (content.Length > _maxBytes)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File exceeds max_bytes limit of {_maxBytes} bytes.");
        var bytes = content.ToArray();
        return await UploadAsync(sc, bytes, OrgFile.ComputeSha256Hex(bytes), mt, filename, ct).ConfigureAwait(false);
    }

    private async Task<OrgFile> UploadAsync(string scope, byte[] bytes, string sha, string mediaType, string? filename, CancellationToken ct)
    {
        var fileId = FileStoreGuards.NewFileId();
        var (dataBlob, metaBlob) = BlobNames(scope, fileId);
        var descriptor = new OrgFile(fileId, sha, mediaType, bytes.LongLength, OrgFile.SanitizeFilename(filename));
        await _container.GetBlobClient(dataBlob).UploadAsync(BinaryData.FromBytes(bytes), overwrite: true, ct).ConfigureAwait(false);
        var metaJson = JsonSerializer.Serialize(new StoredMeta(descriptor, DateTimeOffset.UtcNow));
        await _container.GetBlobClient(metaBlob).UploadAsync(BinaryData.FromString(metaJson), overwrite: true, ct).ConfigureAwait(false);
        return descriptor;
    }

    public async Task<OrgFile?> StatAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var meta = await ReadMetaIfValidAsync(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId), ct).ConfigureAwait(false);
        return meta?.Descriptor;
    }

    public async Task<(OrgFile Descriptor, Stream Content)?> OpenReadAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var id = FileStoreGuards.ValidateFileId(fileId);
        var meta = await ReadMetaIfValidAsync(sc, id, ct).ConfigureAwait(false);
        if (meta is null) return null;
        var (dataBlob, _) = BlobNames(sc, id);
        try
        {
            var stream = await _container.GetBlobClient(dataBlob).OpenReadAsync(cancellationToken: ct).ConfigureAwait(false);
            return (meta.Descriptor, stream);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<(OrgFile Descriptor, byte[] Bytes)?> ReadBytesAsync(string scope, string fileId, long? maxReadBytes = null, CancellationToken ct = default)
    {
        var opened = await OpenReadAsync(scope, fileId, ct).ConfigureAwait(false);
        if (opened is null) return null;
        await using var stream = opened.Value.Content;
        var cap = maxReadBytes ?? _maxBytes;
        if (opened.Value.Descriptor.SizeBytes > cap)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File '{fileId}' ({opened.Value.Descriptor.SizeBytes} bytes) exceeds read limit of {cap} bytes.");
        var (bytes, _) = await FileStoreGuards.ReadBoundedAndHashAsync(stream, cap, ct).ConfigureAwait(false);
        return (opened.Value.Descriptor, bytes);
    }

    public async Task<bool> DeleteAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var (dataBlob, metaBlob) = BlobNames(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId));
        var d1 = await _container.GetBlobClient(dataBlob).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        var d2 = await _container.GetBlobClient(metaBlob).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
        return d1.Value || d2.Value;
    }

    private async Task<StoredMeta?> ReadMetaIfValidAsync(string scope, string fileId, CancellationToken ct)
    {
        var (dataBlob, metaBlob) = BlobNames(scope, fileId);
        try
        {
            var resp = await _container.GetBlobClient(metaBlob).DownloadContentAsync(ct).ConfigureAwait(false);
            var meta = JsonSerializer.Deserialize<StoredMeta>(resp.Value.Content.ToString());
            if (meta is null) return null;
            if (_ttl is { } t && DateTimeOffset.UtcNow - meta.StoredAtUtc > t)
            {
                await _container.GetBlobClient(dataBlob).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
                await _container.GetBlobClient(metaBlob).DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false);
                return null;
            }
            return meta;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }
}
