using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Npgsql;

namespace AutoOrg.Server;

public sealed class PostgresDeferredRoleTaskStore : IPagedRoleTaskStore
{
    private readonly PostgresConnectionSource _db;
    private readonly long _mountedAt;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public PostgresDeferredRoleTaskStore(PostgresConnectionSource db)
    {
        _db = db;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_pending_role_tasks (
                scope TEXT NOT NULL,
                task_id TEXT NOT NULL,
                payload_json JSONB NOT NULL,
                requested_at TIMESTAMPTZ NOT NULL,
                expires_at TIMESTAMPTZ,
                PRIMARY KEY (scope, task_id)
            );
            CREATE INDEX IF NOT EXISTS ix_autoorg_pending_role_tasks_expires
                ON autoorg_pending_role_tasks (scope, expires_at)
                WHERE expires_at IS NOT NULL;
            CREATE SEQUENCE IF NOT EXISTS autoorg_role_sla_revision;
            CREATE TABLE IF NOT EXISTS autoorg_role_sla_changes (
                scope TEXT NOT NULL,
                role_name TEXT NOT NULL,
                revision BIGINT NOT NULL,
                sla_ticks BIGINT,
                PRIMARY KEY (scope, role_name)
            );
            """);
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT nextval('autoorg_role_sla_revision')", conn);
        _mountedAt = (long)cmd.ExecuteScalar()!;
    }

    // Shared locks allow concurrent writers. A reload takes the exclusive lock before scanning,
    // so a writer either commits before the scan or sees the new policy in its next statement.
    private async Task<DeferredRoleTaskRecord> ForInsertAsync(
        DeferredRoleTaskRecord task, NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock_shared(hashtext('autoorg:role-sla'), hashtext(@scope));
            SELECT sla_ticks FROM autoorg_role_sla_changes
            WHERE scope = @scope AND role_name = @role AND revision > @mounted
            """, conn, tx);
        cmd.Parameters.AddWithValue("scope", task.Scope);
        cmd.Parameters.AddWithValue("role", task.RoleName);
        cmd.Parameters.AddWithValue("mounted", _mountedAt);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return task;
        return task with { ExpiresAt = reader.IsDBNull(0) ? null : task.RequestedAt + TimeSpan.FromTicks(reader.GetInt64(0)) };
    }

    public async Task UpsertAsync(DeferredRoleTaskRecord record, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        record = await ForInsertAsync(record, conn, tx, ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_pending_role_tasks (scope, task_id, payload_json, requested_at, expires_at)
            VALUES (@scope, @id, @payload::jsonb, @at, @exp)
            ON CONFLICT (scope, task_id) DO NOTHING
            """, conn, tx);
        cmd.Parameters.AddWithValue("scope", record.Scope);
        cmd.Parameters.AddWithValue("id", record.TaskId);
        cmd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(record, JsonOpts));
        cmd.Parameters.AddWithValue("at", record.RequestedAt);
        cmd.Parameters.AddWithValue("exp", record.ExpiresAt is { } exp ? exp : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<DeferredRoleTaskRecord> Rows, int Total)> PageAsync(
        string scope, int offset, int limit, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        // One statement keeps count and data on the same snapshot even when the page is empty.
        await using var cmd = new NpgsqlCommand("""
            SELECT totals.n, page.payload_json::text
            FROM (SELECT count(*)::int AS n FROM autoorg_pending_role_tasks WHERE scope = @scope) totals
            LEFT JOIN (
                SELECT requested_at, task_id, payload_json FROM autoorg_pending_role_tasks
                WHERE scope = @scope ORDER BY requested_at, task_id LIMIT @take OFFSET @skip
            ) page ON true
            ORDER BY page.requested_at, page.task_id
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("take", limit);
        cmd.Parameters.AddWithValue("skip", offset);
        var rows = new List<DeferredRoleTaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        int total = 0;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            total = reader.GetInt32(0);
            if (!reader.IsDBNull(1)) rows.Add(JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(1), JsonOpts)!);
        }
        return (rows, total);
    }

    public async Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(string scope, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope ORDER BY requested_at, task_id", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        var rows = new List<DeferredRoleTaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(0), JsonOpts)!);
        return rows;
    }

    public async Task<IReadOnlyList<DeferredRoleTaskRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT payload_json::text FROM autoorg_pending_role_tasks
            WHERE scope = @scope
              AND expires_at IS NOT NULL
              AND expires_at <= @now
              AND COALESCE((payload_json->>'resolving')::boolean, false) = false
            ORDER BY expires_at
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("now", now);
        var rows = new List<DeferredRoleTaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(0), JsonOpts)!);
        return rows;
    }

    public async Task<DeferredRoleTaskRecord?> FindAsync(string scope, string taskId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", taskId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
    }

    public async Task<DeferredRoleTaskRecord?> TryClaimAsync(string scope, string taskId, string responseJson, string principalId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", scope);
        select.Parameters.AddWithValue("id", taskId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
        if (current is null || !current.CanClaim(responseJson, principalId))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var next = current with
        {
            Resolving = true,
            ClaimedResponseJson = responseJson,
            ClaimedPrincipalId = principalId,
            ResolvingSince = current.ResolvingSince ?? DateTimeOffset.UtcNow
        };
        await using var update = new NpgsqlCommand(
            "UPDATE autoorg_pending_role_tasks SET payload_json = @payload::jsonb WHERE scope = @scope AND task_id = @id", conn, tx);
        update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(next, JsonOpts));
        update.Parameters.AddWithValue("scope", scope);
        update.Parameters.AddWithValue("id", taskId);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<DeferredRoleTaskRecord?> TryResolveExpiredAsync(
        string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (replacement is not null)
            replacement = await ForInsertAsync(replacement, conn, tx, ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", scope);
        select.Parameters.AddWithValue("id", taskId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
        if (current is null || current.Resolving || !current.IsExpired(now))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        if (replacement is not null && string.Equals(replacement.TaskId, taskId, StringComparison.Ordinal))
        {
            await using var update = new NpgsqlCommand("""
                UPDATE autoorg_pending_role_tasks
                SET payload_json = @payload::jsonb, requested_at = @at, expires_at = @exp
                WHERE scope = @scope AND task_id = @id
                """, conn, tx);
            update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(replacement, JsonOpts));
            update.Parameters.AddWithValue("at", replacement.RequestedAt);
            update.Parameters.AddWithValue("exp", replacement.ExpiresAt is { } exp ? exp : DBNull.Value);
            update.Parameters.AddWithValue("scope", scope);
            update.Parameters.AddWithValue("id", taskId);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await using var del = new NpgsqlCommand(
                "DELETE FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id", conn, tx);
            del.Parameters.AddWithValue("scope", scope);
            del.Parameters.AddWithValue("id", taskId);
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (replacement is not null)
            {
                await using var ins = new NpgsqlCommand("""
                    INSERT INTO autoorg_pending_role_tasks (scope, task_id, payload_json, requested_at, expires_at)
                    VALUES (@scope, @id, @payload::jsonb, @at, @exp)
                    ON CONFLICT (scope, task_id) DO NOTHING
                    """, conn, tx);
                ins.Parameters.AddWithValue("scope", replacement.Scope);
                ins.Parameters.AddWithValue("id", replacement.TaskId);
                ins.Parameters.AddWithValue("payload", JsonSerializer.Serialize(replacement, JsonOpts));
                ins.Parameters.AddWithValue("at", replacement.RequestedAt);
                ins.Parameters.AddWithValue("exp", replacement.ExpiresAt is { } exp ? exp : DBNull.Value);
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return current;
    }

    public async Task ApplyRoleSlasAsync(string scope, IReadOnlyDictionary<string, TimeSpan?> roleSlas, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var publish = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(hashtext('autoorg:role-sla'), hashtext(@scope));
            INSERT INTO autoorg_role_sla_changes (scope, role_name, revision, sla_ticks)
            SELECT @scope, role_name, nextval('autoorg_role_sla_revision'), ticks
            FROM unnest(@roles, @ticks) AS changes(role_name, ticks)
            ON CONFLICT (scope, role_name) DO UPDATE
            SET revision = EXCLUDED.revision, sla_ticks = EXCLUDED.sla_ticks
            """, conn, tx))
        {
            publish.Parameters.AddWithValue("scope", scope);
            publish.Parameters.AddWithValue("roles", roleSlas.Keys.ToArray());
            publish.Parameters.AddWithValue("ticks", roleSlas.Values.Select(s => s?.Ticks).ToArray());
            await publish.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var toUpdate = new List<(string TaskId, DeferredRoleTaskRecord Updated)>();
        await using (var select = new NpgsqlCommand(
            "SELECT task_id, payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND expires_at IS NULL AND payload_json->>'roleName' = ANY(@roles) FOR UPDATE", conn, tx))
        {
            select.Parameters.AddWithValue("scope", scope);
            select.Parameters.AddWithValue("roles", roleSlas.Keys.ToArray());
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var rec = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(reader.GetString(1), JsonOpts);
                if (rec is null || rec.ExpiresAt is not null) continue;
                if (roleSlas.GetValueOrDefault(rec.RoleName) is not { } sla) continue;
                toUpdate.Add((id, rec with { ExpiresAt = rec.RequestedAt + sla }));
            }
        }
        foreach (var (id, updated) in toUpdate)
        {
            await using var upd = new NpgsqlCommand(
                "UPDATE autoorg_pending_role_tasks SET payload_json = @payload::jsonb, expires_at = @exp WHERE scope = @scope AND task_id = @id", conn, tx);
            upd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(updated, JsonOpts));
            upd.Parameters.AddWithValue("exp", updated.ExpiresAt!.Value);
            upd.Parameters.AddWithValue("scope", scope);
            upd.Parameters.AddWithValue("id", id);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task ReleaseClaimAsync(string scope, string taskId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            UPDATE autoorg_pending_role_tasks
            SET payload_json = payload_json || '{"resolving":false,"claimedResponseJson":null,"claimedPrincipalId":null,"resolvingSince":null}'::jsonb
            WHERE scope = @scope AND task_id = @id AND COALESCE((payload_json->>'recoveryStarted')::boolean, false) = false
            """, conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", taskId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<DeferredRoleTaskRecord?> TryStartRecoveryAsync(DeferredRoleTaskRecord candidate, DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var select = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("scope", candidate.Scope);
        select.Parameters.AddWithValue("id", candidate.TaskId);
        var raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var current = JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
        if (current is null || !string.Equals(current.ClaimedResponseJson, candidate.ClaimedResponseJson, StringComparison.Ordinal) || !current.IsStaleClaim(cutoff))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        var pinned = current with { RecoveryStarted = true };
        await using var update = new NpgsqlCommand(
            "UPDATE autoorg_pending_role_tasks SET payload_json = @payload::jsonb WHERE scope = @scope AND task_id = @id", conn, tx);
        update.Parameters.AddWithValue("payload", JsonSerializer.Serialize(pinned, JsonOpts));
        update.Parameters.AddWithValue("scope", candidate.Scope);
        update.Parameters.AddWithValue("id", candidate.TaskId);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return pinned;
    }

    public async Task<DeferredRoleTaskRecord?> TryRemoveAsync(string scope, string taskId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "DELETE FROM autoorg_pending_role_tasks WHERE scope = @scope AND task_id = @id RETURNING payload_json::text", conn);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("id", taskId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<DeferredRoleTaskRecord>(raw, JsonOpts);
    }
}
