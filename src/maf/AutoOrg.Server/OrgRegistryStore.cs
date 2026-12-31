using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using Npgsql;

namespace AutoOrg.Server;

public static partial class OrgIdValidator
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z")]
    private static partial Regex ValidOrgIdRegex();

    public static bool IsValid(string? orgId)
        => !string.IsNullOrWhiteSpace(orgId) && ValidOrgIdRegex().IsMatch(orgId);

    public static void ThrowIfInvalid(string? orgId)
    {
        if (!IsValid(orgId))
            throw new ArgumentException(
                $"Invalid orgId '{orgId}'. Must match ^[A-Za-z0-9][A-Za-z0-9_-]{{0,63}}$ (no slashes, dots, or colons).");
    }
}

public sealed class DeploymentConflictException() : Exception(
    "The deployment changed or is incompatible. Refresh before retrying; use a fresh org ID for a different conservation program or actor store.");

public sealed record OrgDeploymentRecord(
    string OrgId,
    long Generation,
    string Status, // "active", "paused", or one of the constants below
    string OrgName,
    string OrgVersion,
    string ContractSha256,
    string LawSha256,
    string BundleJson,
    string RawAorgSource,
    string? BindingsToml,
    DateTimeOffset UpdatedAt,
    string UpgradePolicyName = "MigrateInPlace",
    string? Incarnation = null)
{
    /// <summary>
    /// The deployment incarnation's durable scope (its inbox): assigned by the registry at first deploy, kept across
    /// compatible updates, pause, and resume, and new after a delete and redeploy. A legacy record has
    /// none and keeps the bare org id.
    /// </summary>
    [JsonIgnore]
    public string InboxScope => string.IsNullOrEmpty(Incarnation) ? OrgId : Incarnation;

    public string? ConservationStoreId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConservationInboxLocator { get; init; }
    /// <summary>Stopped to be moved to another host, given to it for good, being received from one, or received but missing something it needs.</summary>
    public const string Moving = "moving", Moved = "moved", Arriving = "arriving", NeedsSetup = "needs_setup";
    /// <summary>Runs on no replica of this host.</summary>
    [JsonIgnore]
    public bool IsStopped => Status is Moving or Moved or Arriving or NeedsSetup;
    /// <summary>Only the move itself may change it, whatever else is asked for at the same time.</summary>
    [JsonIgnore]
    public bool IsMoving => Status is Moving or Moved or Arriving;
    internal static bool IsMoveAction(string action) => action.StartsWith("move:", StringComparison.Ordinal);
    public const string DraftMode = "draft";
    public const string LiveMode = "live";
    /// <summary>Whether tools reach the outside world: `draft` (all simulated), `live`, or null when the host decides (`--mock-tools`).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolMode { get; init; }
    [JsonIgnore]
    public bool IsDraft => ToolMode == DraftMode;
    [JsonIgnore]
    public bool RequiresFreshState => ConservationStoreId is not null;

    internal void ValidateSave(OrgDeploymentRecord? previous, string action)
    {
        if (action != "deploy" && (previous is null || Generation != previous.Generation))
            throw new DeploymentConflictException();
        if (previous is { IsMoving: true } && !IsMoveAction(action)) throw new DeploymentConflictException();
        if (previous is null || !(RequiresFreshState || previous.RequiresFreshState)) return;
        if (ContractSha256 != previous.ContractSha256 || ConservationStoreId != previous.ConservationStoreId ||
            ConservationInboxLocator != previous.ConservationInboxLocator ||
            (action != "deploy" && Incarnation != previous.Incarnation))
            throw new DeploymentConflictException();
    }

    public static string NewIncarnation(string orgId) => $"{orgId}#{Guid.NewGuid():N}";
}

public sealed record OrgDeploymentHistoryEntry(
    long Generation,
    string OrgVersion,
    string ContractSha256,
    string LawSha256,
    string Action,
    DateTimeOffset Timestamp);

/// <summary>
/// Durable multi-org registry powering `aorg-server --mode api` across horizontally scaled pods.
/// Implements the authoritative registry side of `specs/tla/MultiOrgControlPlane.tla`.
/// </summary>
public interface IOrgRegistryStore : IDisposable
{
    string BackendDescription { get; }
    bool SupportsConditionalDelete => false;
    /// <summary>Every save checks conservation compatibility against the current row atomically with publication,
    /// including ordinary replacements, and preserves the incarnation until deletion.</summary>
    bool SupportsAtomicConservationSave => false;
    Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default);
    /// <summary>The organizations whose id starts with <paramref name="prefix"/>.</summary>
    async Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(string prefix, CancellationToken ct = default)
        => (await ListAsync(ct).ConfigureAwait(false)).Where(o => o.OrgId.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default);
    Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default);
    Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default);
    Task<bool> DeleteAsync(string orgId, CancellationToken ct = default);
    Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        => throw new NotSupportedException("This registry does not support conditional retirement of a conservation deployment.");
    Task StartChangeListenerAsync(Func<string, long, Task> onOrgChanged, CancellationToken ct = default) => Task.CompletedTask;
    /// <summary>Has every process look at these organizations again, for a change that isn't in their records.</summary>
    Task AnnounceAsync(IReadOnlyCollection<string> orgIds, CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class InMemoryOrgRegistryStore : IOrgRegistryStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, OrgDeploymentRecord> _orgs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<OrgDeploymentHistoryEntry>> _history = new(StringComparer.Ordinal);
    private readonly List<Func<string, long, Task>> _listeners = [];

    public string BackendDescription => "in_memory";
    public bool SupportsConditionalDelete => true;
    public bool SupportsAtomicConservationSave => true;

    public Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<OrgDeploymentRecord>>(_orgs.Values.OrderBy(o => o.OrgId, StringComparer.Ordinal).ToList());
    }

    public Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_orgs.TryGetValue(orgId, out var r) ? r : null);
    }

    public Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<OrgDeploymentHistoryEntry>>(
            _history.TryGetValue(orgId, out var list) ? list.ToList() : []);
    }

    public async Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default)
    {
        OrgIdValidator.ThrowIfInvalid(record.OrgId);
        OrgDeploymentRecord saved;
        List<Func<string, long, Task>> listeners;
        lock (_lock)
        {
            var found = _orgs.TryGetValue(record.OrgId, out var existing);
            record.ValidateSave(existing, action);
            saved = record with
            {
                Generation = found ? existing!.Generation + 1 : 1, UpdatedAt = DateTimeOffset.UtcNow,
                Incarnation = found ? existing!.Incarnation : OrgDeploymentRecord.NewIncarnation(record.OrgId)
            };
            _orgs[record.OrgId] = saved;
            if (!_history.TryGetValue(record.OrgId, out var hist))
                hist = _history[record.OrgId] = [];
            hist.Add(new OrgDeploymentHistoryEntry(saved.Generation, saved.OrgVersion, saved.ContractSha256, saved.LawSha256, action, saved.UpdatedAt));
            listeners = _listeners.ToList();
        }
        foreach (var l in listeners)
        {
            try { await l(saved.OrgId, saved.Generation).ConfigureAwait(false); } catch { }
        }
        return saved;
    }

    public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => DeleteCoreAsync(orgId, null);
    public Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        => DeleteCoreAsync(expected.OrgId, expected);

    private async Task<bool> DeleteCoreAsync(string orgId, OrgDeploymentRecord? expected)
    {
        bool removed;
        List<Func<string, long, Task>> listeners;
        lock (_lock)
        {
            if (expected is not null && (!_orgs.TryGetValue(orgId, out var current) ||
                current.Generation != expected.Generation || current.Incarnation != expected.Incarnation))
                throw new DeploymentConflictException();
            removed = _orgs.Remove(orgId);
            _history.Remove(orgId);
            listeners = _listeners.ToList();
        }
        if (removed)
        {
            foreach (var l in listeners)
            {
                try { await l(orgId, -1).ConfigureAwait(false); } catch { }
            }
        }
        return removed;
    }

    public Task StartChangeListenerAsync(Func<string, long, Task> onOrgChanged, CancellationToken ct = default)
    {
        lock (_lock) _listeners.Add(onOrgChanged);
        return Task.CompletedTask;
    }

    public void Dispose() { }
}

public sealed class JsonDirOrgRegistryStore : IOrgRegistryStore
{
    private sealed record PersistedEnvelope(OrgDeploymentRecord Current, List<OrgDeploymentHistoryEntry> History);
    private readonly string _dir;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string BackendDescription => $"json_dir ({_dir})";
    public bool SupportsConditionalDelete => true;
    public bool SupportsAtomicConservationSave => true;

    public JsonDirOrgRegistryStore(string directory)
    {
        _dir = Path.GetFullPath(directory);
        Directory.CreateDirectory(_dir);
    }

    internal FileStream AcquireConservationOwner()
        => new(Path.Combine(_dir, ".conservation-owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static async Task<PersistedEnvelope?> ReadAsync(string path, CancellationToken ct)
    {
        try { return JsonSerializer.Deserialize<PersistedEnvelope>(await AtomicFileIO.ReadAllTextAsync(path, ct).ConfigureAwait(false)); }
        catch (JsonException ex) { throw new InvalidDataException($"{path} is damaged and can't be read. Restore it from a backup.", ex); }
    }

    private string FileFor(string orgId)
    {
        OrgIdValidator.ThrowIfInvalid(orgId);
        return Path.Combine(_dir, $"{orgId}.org.json");
    }

    private async Task<FileStream> AcquireWriterAsync(CancellationToken ct)
    {
        // Lock a stable file: atomic replacement changes the identity of the record itself.
        var path = Path.Combine(_dir, ".registry-writer.lock");
        for (int retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            // Sharing violations: Windows, Linux, macOS.
            catch (IOException ex) when (retry < 100 && (ex.HResult & 0xffff) is 32 or 11 or 35)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = new List<OrgDeploymentRecord>();
            foreach (var path in Directory.EnumerateFiles(_dir, "*.org.json"))
            {
                // One damaged file must not take the other organizations down with it.
                try { if (await ReadAsync(path, ct).ConfigureAwait(false) is { } env) list.Add(env.Current); }
                catch (InvalidDataException ex) { Console.Error.WriteLine($"[aorg-server] skipped an organization: {ex.Message}"); }
            }
            return list.OrderBy(o => o.OrgId, StringComparer.Ordinal).ToList();
        }
        finally { _gate.Release(); }
    }

    public async Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(orgId);
            if (!File.Exists(path)) return null;
            var env = await ReadAsync(path, ct).ConfigureAwait(false);
            return env?.Current.OrgId == orgId ? env.Current : null;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(orgId);
            if (!File.Exists(path)) return [];
            var env = await ReadAsync(path, ct).ConfigureAwait(false);
            return env?.Current.OrgId == orgId ? env.History : [];
        }
        finally { _gate.Release(); }
    }

    public async Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(record.OrgId);
            using var writer = await AcquireWriterAsync(ct).ConfigureAwait(false);
            PersistedEnvelope? existing = File.Exists(path)
                ? await ReadAsync(path, ct).ConfigureAwait(false)
                : null;
            // Some disks ignore case, so two ids can name the same file.
            if (existing is not null && existing.Current.OrgId != record.OrgId)
                throw new InvalidOperationException($"'{record.OrgId}' differs from the existing organization '{existing.Current.OrgId}' only in letter case. Choose another id.");
            record.ValidateSave(existing?.Current, action);
            var saved = record with
            {
                Generation = existing is not null ? existing.Current.Generation + 1 : 1, UpdatedAt = DateTimeOffset.UtcNow,
                Incarnation = existing is not null ? existing.Current.Incarnation : OrgDeploymentRecord.NewIncarnation(record.OrgId)
            };
            var hist = existing?.History ?? [];
            hist.Add(new OrgDeploymentHistoryEntry(saved.Generation, saved.OrgVersion, saved.ContractSha256, saved.LawSha256, action, saved.UpdatedAt));
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                {
                    await JsonSerializer.SerializeAsync(stream, new PersistedEnvelope(saved, hist), cancellationToken: ct).ConfigureAwait(false);
                    // Otherwise a power cut can keep the new name and lose what is in it.
                    stream.Flush(flushToDisk: true);
                }
                await AtomicFileIO.ReplaceAsync(tmp, path, ct).ConfigureAwait(false);
            }
            catch
            {
                AtomicFileIO.TryDelete(tmp);
                throw;
            }
            return saved;
        }
        finally { _gate.Release(); }
    }

    public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => DeleteCoreAsync(orgId, null, ct);
    public Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        => DeleteCoreAsync(expected.OrgId, expected, ct);

    private async Task<bool> DeleteCoreAsync(string orgId, OrgDeploymentRecord? expected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(orgId);
            using var writer = await AcquireWriterAsync(ct).ConfigureAwait(false);
            var current = File.Exists(path) ? await ReadAsync(path, ct).ConfigureAwait(false) : null;
            if (current?.Current.OrgId != orgId)
            {
                if (expected is not null) throw new DeploymentConflictException();
                return false;
            }
            if (expected is not null)
            {
                if (current.Current.Generation != expected.Generation || current.Current.Incarnation != expected.Incarnation)
                    throw new DeploymentConflictException();
            }
            await AtomicFileIO.DeleteAsync(path, ct).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}

/// <summary>
/// PostgreSQL multi-org registry with `NOTIFY autoorg_org_changed` fan-out and `LISTEN` subscriber.
/// Paired with periodic polling and per-turn version fencing per `specs/tla/MultiOrgControlPlane.tla`.
/// </summary>
public sealed class PostgresOrgRegistryStore : IOrgRegistryStore
{
    private const string NotifyChannel = "autoorg_org_changed";
    private readonly PostgresConnectionSource _db;
    private CancellationTokenSource? _listenCts;

    public string BackendDescription => "postgres (LISTEN/NOTIFY)";
    public bool SupportsConditionalDelete => true;
    public bool SupportsAtomicConservationSave => true;

    public PostgresOrgRegistryStore(string connectionString)
        : this(PostgresConnectionSource.ForConnectionString(connectionString)) { }

    public PostgresOrgRegistryStore(PostgresConnectionSource db)
    {
        _db = db;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_orgs (
                org_id TEXT PRIMARY KEY,
                generation BIGINT NOT NULL DEFAULT 1,
                status TEXT NOT NULL DEFAULT 'active',
                org_name TEXT NOT NULL,
                org_version TEXT NOT NULL,
                contract_sha256 TEXT NOT NULL,
                law_sha256 TEXT NOT NULL,
                bundle_json TEXT NOT NULL,
                raw_aorg_source TEXT NOT NULL DEFAULT '',
                bindings_toml TEXT NULL,
                upgrade_policy TEXT NOT NULL DEFAULT 'MigrateInPlace',
                incarnation TEXT NULL,
                conservation_store_id TEXT NULL,
                conservation_inbox_locator TEXT NULL,
                tool_mode TEXT NULL,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS autoorg_org_history (
                id BIGSERIAL PRIMARY KEY,
                org_id TEXT NOT NULL,
                generation BIGINT NOT NULL,
                org_version TEXT NOT NULL,
                contract_sha256 TEXT NOT NULL,
                law_sha256 TEXT NOT NULL,
                action TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            DO $$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_attribute
                               WHERE attrelid = 'autoorg_orgs'::regclass AND attname = 'tool_mode' AND NOT attisdropped) THEN
                    ALTER TABLE autoorg_orgs ADD COLUMN IF NOT EXISTS tool_mode TEXT NULL;
                END IF;
            END $$;
            """);
    }

    public Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default) => ListAsync("", ct);

    public async Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(string prefix, CancellationToken ct = default)
    {
        var list = new List<OrgDeploymentRecord>();
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT org_id, generation, status, org_name, org_version, contract_sha256, law_sha256, bundle_json, raw_aorg_source, bindings_toml, updated_at, upgrade_policy, incarnation, conservation_store_id, conservation_inbox_locator, tool_mode FROM autoorg_orgs WHERE STARTS_WITH(org_id, @prefix) ORDER BY org_id",
            conn);
        cmd.Parameters.AddWithValue("prefix", prefix);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadRecord(r));
        return list;
    }

    public async Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT org_id, generation, status, org_name, org_version, contract_sha256, law_sha256, bundle_json, raw_aorg_source, bindings_toml, updated_at, upgrade_policy, incarnation, conservation_store_id, conservation_inbox_locator, tool_mode FROM autoorg_orgs WHERE org_id = @id",
            conn);
        cmd.Parameters.AddWithValue("id", orgId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadRecord(r) : null;
    }

    public async Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default)
    {
        var list = new List<OrgDeploymentHistoryEntry>();
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT generation, org_version, contract_sha256, law_sha256, action, created_at FROM autoorg_org_history WHERE org_id = @id ORDER BY id",
            conn);
        cmd.Parameters.AddWithValue("id", orgId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new OrgDeploymentHistoryEntry(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5)));
        return list;
    }

    public async Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default)
    {
        OrgIdValidator.ThrowIfInvalid(record.OrgId);
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        long nextGen;
        string? incarnation;
        // Decide against the row being replaced, not a preflight read that can race another deployment.
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_orgs (org_id, generation, status, org_name, org_version, contract_sha256, law_sha256, bundle_json, raw_aorg_source, bindings_toml, upgrade_policy, incarnation, conservation_store_id, conservation_inbox_locator, tool_mode, updated_at)
            SELECT @id, 1, @st, @name, @ver, @csha, @lsha, @bjson, @raw, @btoml, @upol, @inc, @store, @inbox, @tmode, NOW()
            WHERE @deploy OR EXISTS (SELECT 1 FROM autoorg_orgs WHERE org_id = @id AND generation = @generation FOR UPDATE)
            ON CONFLICT (org_id) DO UPDATE SET
                generation = autoorg_orgs.generation + 1,
                status = EXCLUDED.status,
                org_name = EXCLUDED.org_name,
                org_version = EXCLUDED.org_version,
                contract_sha256 = EXCLUDED.contract_sha256,
                law_sha256 = EXCLUDED.law_sha256,
                bundle_json = EXCLUDED.bundle_json,
                raw_aorg_source = EXCLUDED.raw_aorg_source,
                bindings_toml = EXCLUDED.bindings_toml,
                upgrade_policy = EXCLUDED.upgrade_policy,
                tool_mode = EXCLUDED.tool_mode,
                updated_at = NOW()
            WHERE (@move OR autoorg_orgs.status NOT IN ('moving', 'moved', 'arriving'))
              AND ((autoorg_orgs.conservation_store_id IS NULL AND EXCLUDED.conservation_store_id IS NULL)
               OR (autoorg_orgs.conservation_store_id = EXCLUDED.conservation_store_id
                   AND autoorg_orgs.conservation_inbox_locator IS NOT DISTINCT FROM EXCLUDED.conservation_inbox_locator
                   AND autoorg_orgs.contract_sha256 = EXCLUDED.contract_sha256
                   AND (@deploy OR autoorg_orgs.incarnation = @expected_inc)))
            RETURNING generation, incarnation
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", record.OrgId);
            cmd.Parameters.AddWithValue("st", record.Status);
            cmd.Parameters.AddWithValue("name", record.OrgName);
            cmd.Parameters.AddWithValue("ver", record.OrgVersion);
            cmd.Parameters.AddWithValue("csha", record.ContractSha256);
            cmd.Parameters.AddWithValue("lsha", record.LawSha256);
            cmd.Parameters.AddWithValue("bjson", record.BundleJson);
            cmd.Parameters.AddWithValue("raw", record.RawAorgSource);
            cmd.Parameters.AddWithValue("btoml", (object?)record.BindingsToml ?? DBNull.Value);
            cmd.Parameters.AddWithValue("upol", string.IsNullOrWhiteSpace(record.UpgradePolicyName) ? "MigrateInPlace" : record.UpgradePolicyName);
            cmd.Parameters.AddWithValue("inc", OrgDeploymentRecord.NewIncarnation(record.OrgId));
            cmd.Parameters.AddWithValue("store", (object?)record.ConservationStoreId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("inbox", (object?)record.ConservationInboxLocator ?? DBNull.Value);
            cmd.Parameters.AddWithValue("tmode", (object?)record.ToolMode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("deploy", action == "deploy");
            cmd.Parameters.AddWithValue("move", OrgDeploymentRecord.IsMoveAction(action));
            cmd.Parameters.AddWithValue("generation", record.Generation);
            cmd.Parameters.AddWithValue("expected_inc", (object?)record.Incarnation ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new DeploymentConflictException();
            nextGen = r.GetInt64(0);
            incarnation = r.IsDBNull(1) ? null : r.GetString(1);
        }

        await using (var hCmd = new NpgsqlCommand("""
            INSERT INTO autoorg_org_history (org_id, generation, org_version, contract_sha256, law_sha256, action)
            VALUES (@id, @gen, @ver, @csha, @lsha, @act)
            """, conn, tx))
        {
            hCmd.Parameters.AddWithValue("id", record.OrgId);
            hCmd.Parameters.AddWithValue("gen", nextGen);
            hCmd.Parameters.AddWithValue("ver", record.OrgVersion);
            hCmd.Parameters.AddWithValue("csha", record.ContractSha256);
            hCmd.Parameters.AddWithValue("lsha", record.LawSha256);
            hCmd.Parameters.AddWithValue("act", action);
            await hCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var nCmd = new NpgsqlCommand("SELECT pg_notify(@ch, @payload)", conn, tx))
        {
            nCmd.Parameters.AddWithValue("ch", NotifyChannel);
            nCmd.Parameters.AddWithValue("payload", $"{record.OrgId}:{nextGen}");
            await nCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return record with { Generation = nextGen, UpdatedAt = DateTimeOffset.UtcNow, Incarnation = incarnation };
    }

    public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => DeleteCoreAsync(orgId, null, ct);
    public Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        => DeleteCoreAsync(expected.OrgId, expected, ct);

    private async Task<bool> DeleteCoreAsync(string orgId, OrgDeploymentRecord? expected, CancellationToken ct)
    {
        OrgIdValidator.ThrowIfInvalid(orgId);
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        long deletedGen = 0;
        string deletedVer = "", deletedC = "", deletedL = "";
        await using (var cmd = new NpgsqlCommand(
            """
            DELETE FROM autoorg_orgs WHERE org_id = @id
              AND (@unconditional OR (generation = @generation AND incarnation IS NOT DISTINCT FROM @incarnation))
            RETURNING generation, org_version, contract_sha256, law_sha256
            """,
            conn, tx))
        {
            cmd.Parameters.AddWithValue("id", orgId);
            cmd.Parameters.AddWithValue("unconditional", expected is null);
            cmd.Parameters.AddWithValue("generation", expected?.Generation ?? 0L);
            cmd.Parameters.AddWithValue("incarnation", NpgsqlTypes.NpgsqlDbType.Text, (object?)expected?.Incarnation ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (expected is not null) throw new DeploymentConflictException();
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }
            deletedGen = r.GetInt64(0);
            deletedVer = r.GetString(1);
            deletedC = r.GetString(2);
            deletedL = r.GetString(3);
        }

        await using (var hCmd = new NpgsqlCommand("""
            INSERT INTO autoorg_org_history (org_id, generation, org_version, contract_sha256, law_sha256, action)
            VALUES (@id, @gen, @ver, @csha, @lsha, 'delete')
            """, conn, tx))
        {
            hCmd.Parameters.AddWithValue("id", orgId);
            hCmd.Parameters.AddWithValue("gen", deletedGen);
            hCmd.Parameters.AddWithValue("ver", deletedVer);
            hCmd.Parameters.AddWithValue("csha", deletedC);
            hCmd.Parameters.AddWithValue("lsha", deletedL);
            await hCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var nCmd = new NpgsqlCommand("SELECT pg_notify(@ch, @payload)", conn, tx))
        {
            nCmd.Parameters.AddWithValue("ch", NotifyChannel);
            nCmd.Parameters.AddWithValue("payload", $"{orgId}:-1");
            await nCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task AnnounceAsync(IReadOnlyCollection<string> orgIds, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT pg_notify(@ch, id || ':0') FROM UNNEST(@ids) AS ids(id)", conn);
        cmd.Parameters.AddWithValue("ch", NotifyChannel);
        cmd.Parameters.AddWithValue("ids", orgIds.ToArray());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task StartChangeListenerAsync(Func<string, long, Task> onOrgChanged, CancellationToken ct = default)
    {
        _listenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _listenCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var conn = await _db.OpenConnectionAsync(token).ConfigureAwait(false);
                    conn.Notification += (_, e) =>
                    {
                        var sep = e.Payload.LastIndexOf(':');
                        if (sep > 0 && long.TryParse(e.Payload[(sep + 1)..], out var gen))
                            _ = Task.Run(() => onOrgChanged(e.Payload[..sep], gen));
                    };
                    await using (var listen = new NpgsqlCommand($"LISTEN {NotifyChannel}", conn))
                        await listen.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    while (!token.IsCancellationRequested)
                        await conn.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, token);
        return Task.CompletedTask;
    }

    private static OrgDeploymentRecord ReadRecord(NpgsqlDataReader r) => new(
        OrgId: r.GetString(0),
        Generation: r.GetInt64(1),
        Status: r.GetString(2),
        OrgName: r.GetString(3),
        OrgVersion: r.GetString(4),
        ContractSha256: r.GetString(5),
        LawSha256: r.GetString(6),
        BundleJson: r.GetString(7),
        RawAorgSource: r.GetString(8),
        BindingsToml: r.IsDBNull(9) ? null : r.GetString(9),
        UpdatedAt: r.GetFieldValue<DateTimeOffset>(10),
        UpgradePolicyName: r.IsDBNull(11) ? "MigrateInPlace" : r.GetString(11),
        Incarnation: r.IsDBNull(12) ? null : r.GetString(12))
        {
            ConservationStoreId = r.IsDBNull(13) ? null : r.GetString(13),
            ConservationInboxLocator = r.IsDBNull(14) ? null : r.GetString(14),
            ToolMode = r.IsDBNull(15) ? null : r.GetString(15)
        };

    public void Dispose()
    {
        try { _listenCts?.Cancel(); } catch { }
        _listenCts?.Dispose();
    }
}

/// <summary>
/// Strict multi-tenant `{orgId}::` namespacing wrapper over any `IActorStateStore`
/// (isolating actor rows, `pg_advisory_lock` keys, and stale-outbox recovery across orgs).
/// </summary>
public sealed class NamespacedActorStateStore(string orgId, IActorStateStore inner) : IActorStateStore
{
    internal TurnShare? Share { get; init; }
    private readonly string _prefix = $"{orgId}::";
    public bool IsDistributed => inner.IsDistributed;

    private string Prefix(string actorName) => $"{_prefix}{actorName}";

    private IReadOnlyDictionary<string, ActorDecl> PrefixMap(IReadOnlyDictionary<string, ActorDecl> actors)
    {
        var map = new Dictionary<string, ActorDecl>(StringComparer.Ordinal);
        foreach (var (name, decl) in actors)
            map[Prefix(name)] = decl;
        return map;
    }

    private ActorPersistedEntry Unprefix(ActorPersistedEntry entry)
        => entry.ActorName.StartsWith(_prefix, StringComparison.Ordinal)
            ? entry with { ActorName = entry.ActorName[_prefix.Length..] }
            : entry;

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
    {
        var all = await inner.LoadAllAsync(PrefixMap(actors), ct).ConfigureAwait(false);
        return all.Where(e => e.ActorName.StartsWith(_prefix, StringComparison.Ordinal)).Select(Unprefix).ToList();
    }

    public async Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        var entry = await inner.LoadOneAsync(Prefix(actorName), key, actor, ct).ConfigureAwait(false);
        return entry is null ? null : Unprefix(entry);
    }

    public Task<ActorDeliveryBatch?> LoadPendingBatchAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadPendingBatchAsync(Prefix(actorName), key, actor, batchId, ct);

    public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => await OpenTurnAsync(actorName, key, ct).ConfigureAwait(false);

    public Task<IActorTurn> OpenTurnAsync(string actorName, string key, CancellationToken ct = default)
        => Share is null ? inner.OpenTurnAsync(Prefix(actorName), key, ct)
            : SharedTurns.OpenAsync(Share, () => inner.OpenTurnAsync(Prefix(actorName), key, ct), ct);

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
    {
        var all = await inner.LoadStalePendingOutboxesAsync(PrefixMap(actors), minAge, ct).ConfigureAwait(false);
        return all.Where(e => e.ActorName.StartsWith(_prefix, StringComparison.Ordinal)).Select(Unprefix).ToList();
    }

    public string Capabilities => inner.Capabilities;
    public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        => inner.CommitAsync(Prefix(actorName), key, state, batch, ct);

    public Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadToolBatchHeadAsync(Prefix(actorName), key, actor, batchId, ct);

    public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
        => inner.AcknowledgeAsync(Prefix(actorName), key, batchId, ct);

    public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => inner.TryAcknowledgeBatchAsync(Prefix(actorName), key, batchId, owner, ct);

    public Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(
        string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
        => inner.RecordClaimedBatchFailureAsync(Prefix(actorName), key, batchId, owner, failure, ct);

    public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
        => inner.RecordBatchFailureAsync(Prefix(actorName), key, batchId, failure, ct);

    public Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, CancellationToken ct = default)
        => inner.RequeueClaimedBatchAsync(Prefix(actorName), key, batchId, owner, dead, restartWindow, ct);

    public Task<bool> DiscardDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
        => inner.DiscardDeadBatchAsync(Prefix(actorName), key, batchId, ct);

    public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        => inner.TryClaimBatchAsync(Prefix(actorName), key, batchId, owner, lease, ct);

    public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => inner.ReleaseBatchClaimAsync(Prefix(actorName), key, batchId, owner, ct);

    public Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
        => inner.TryCheckpointBatchAsync(Prefix(actorName), key, batchId, owner, deliveredThrough, ct);

    public Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
        => inner.GetPendingOutboxStatsAsync(actorPrefix is null ? _prefix : Prefix(actorPrefix), ct);
}

public sealed class NamespacedReminderStore(string orgId, IReminderStore inner) : IReminderStore
{
    private readonly string _prefix = $"{orgId}::";
    private string Prefix(string actorName) => $"{_prefix}{actorName}";
    public TimeSpan SafetyReconcileInterval => inner.SafetyReconcileInterval;
    public TimeSpan LeaseDuration { get => inner.LeaseDuration; set => inner.LeaseDuration = value; }

    public Task ScheduleAsync(string actorName, string key, string reminderName, string correlationId, TimeSpan after, TimeSpan? every = null, CancellationToken ct = default)
        => inner.ScheduleAsync(Prefix(actorName), key, reminderName, correlationId, after, every, ct);

    public Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
        => inner.CancelAsync(Prefix(actorName), key, reminderName, ct);

    public Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
        => inner.PeekNextDueAsync(actorPrefix is null ? _prefix : $"{_prefix}{actorPrefix}", ct);

    public async Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var effectivePrefix = actorPrefix is null ? _prefix : $"{_prefix}{actorPrefix}";
        var all = await inner.ClaimDueAsync(effectivePrefix, ct).ConfigureAwait(false);
        return all.Where(t => t.ActorName.StartsWith(_prefix, StringComparison.Ordinal))
            .Select(t => t with { ActorName = t.ActorName[_prefix.Length..] })
            .ToList();
    }

    public Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
        => inner.CompleteAsync(tick with { ActorName = Prefix(tick.ActorName) }, ct);

    public async Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var effectivePrefix = actorPrefix is null ? _prefix : $"{_prefix}{actorPrefix}";
        var all = await inner.ListActiveAsync(effectivePrefix, ct).ConfigureAwait(false);
        return all.Where(t => t.ActorName.StartsWith(_prefix, StringComparison.Ordinal))
            .Select(t => t with { ActorName = t.ActorName[_prefix.Length..] })
            .ToList();
    }

    public Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
        => inner.StartWakeupListenerAsync(onEarlierDue, ct);
}

/// <summary>
/// Pins every inbox operation of one mounted org to its deployment incarnation's storage scope (<see
/// cref="OrgDeploymentRecord.InboxScope"/>; the bare <c>orgId</c> when none is given), whatever scope the caller passes,
/// so a mounted org can never admit into, claim from, read, or purge another org's inbox, or another incarnation of its
/// own, on the shared host-level store. Entries and claims it returns carry <c>orgId</c> as their scope.
/// </summary>
public sealed class NamespacedInboxStore(string orgId, IInboxStore inner, string? incarnation = null, bool retireOnDelete = false) : IInboxStore
{
    private readonly string _scope = incarnation ?? orgId;
    private readonly PostgresInboxStore? _fenced = retireOnDelete ? inner as PostgresInboxStore : null;

    public string Capabilities => inner.Capabilities;
    public TimeSpan SafetyReconcileInterval => inner.SafetyReconcileInterval;
    /// <summary>The storage scope this org's operations are pinned to.</summary>
    public string StorageScope => _scope;

    private InboxClaim Pin(InboxClaim claim) => claim.Scope == _scope ? claim : claim with { Scope = _scope, Entry = Pin(claim.Entry) };
    private InboxEntry Pin(InboxEntry entry) => entry.Scope == _scope ? entry : entry with { Scope = _scope };
    private InboxEntry? Unpin(InboxEntry? entry) => entry is null || entry.Scope == orgId ? entry : entry with { Scope = orgId };
    private InboxClaim? Unpin(InboxClaim? claim) => claim is null ? null : claim with { Scope = orgId, Entry = Unpin(claim.Entry)! };

    public async Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
    {
        var result = _fenced is null
            ? await inner.TryAdmitAsync(Pin(entry), limits, ct).ConfigureAwait(false)
            : await _fenced.TryAdmitToActiveScopeAsync(Pin(entry), limits, ct).ConfigureAwait(false);
        return result with { Entry = Unpin(result.Entry) };
    }

    public async Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
        => (await inner.ClaimLaneHeadsAsync(_scope, owner, max, lease, excludedTargets, ct).ConfigureAwait(false)).Select(c => Unpin(c)!).ToList();

    public async Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
        => Unpin(await inner.TryClaimLaneAsync(_scope, laneKey, owner, lease, ct).ConfigureAwait(false));

    public Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default) => inner.RenewAsync(Pin(claim), lease, ct);
    public Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default) => inner.TransitionAsync(Pin(claim), transition, ct);
    public Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(Pin(claim), ct);

    public Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default)
        => inner.CompleteAsync(_scope, envelopeId, outputsComplete, retention, ct);
    public Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
        => inner.RenewHandoffAsync(_scope, envelopeId, lease, ct);
    public async Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default)
        => Unpin(await inner.GetAsync(_scope, envelopeId, ct).ConfigureAwait(false));
    public async Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default)
        => Unpin(await inner.FindByReceiptAsync(_scope, receiptIdSha256, ct).ConfigureAwait(false));
    public Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.LanePositionAsync(_scope, envelopeId, ct);
    public Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default) => inner.StatsAsync(_scope, topLanes, ct);
    public async Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default)
    {
        var page = await inner.ListAsync(_scope, status, cursor, limit, ct).ConfigureAwait(false);
        return page with { Entries = page.Entries.Select(e => Unpin(e)!).ToList() };
    }
    public Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.RequeueAsync(_scope, envelopeId, ct);
    public Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default) => inner.CancelAsync(_scope, envelopeId, retention, ct);
    public Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.DeleteAsync(_scope, envelopeId, ct);
    public Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default)
        => _fenced?.AppendOutputToActiveScopeAsync(_scope, output, ct) ?? inner.AppendOutputAsync(_scope, output, ct);
    public Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default)
        => inner.ListOutputsAsync(_scope, correlationId, since, ct);
    public Task<InboxOutputPage> ListOutputsAfterAsync(string scope, long? after, int limit, string? msgType = null, CancellationToken ct = default)
        => inner.ListOutputsAfterAsync(_scope, after, limit, msgType, ct);
    public Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default)
        => inner.SweepHandedOffAsync(_scope, olderThan, retention, ct);
    /// <summary>Retention is not scope-specific; every mounted org's dispatcher sweeps the shared store.</summary>
    public Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default) => inner.PurgeExpiredAsync(outputRetention, max, ct);
    public Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default)
        => _fenced?.RetireScopeAsync(_scope, ct) ?? inner.DeleteScopeAsync(_scope, ct);
    public Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default) => inner.GetScopeSecretAsync(_scope, ct);

    public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default)
        => inner.StartWakeupListenerAsync(scope => { if (scope == _scope) onReady(orgId); }, ct);
}
