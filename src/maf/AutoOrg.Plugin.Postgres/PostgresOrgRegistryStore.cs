using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using Npgsql;

namespace AutoOrg.Server;

/// <summary>
/// PostgreSQL multi-org registry with `NOTIFY autoorg_org_changed` fan-out and `LISTEN` subscriber.
/// Paired with periodic polling and per-turn version fencing per `specs/tla/MultiOrgControlPlane.tla`.
/// </summary>
public sealed class PostgresOrgRegistryStore : ISharedOrgRegistryStore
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
