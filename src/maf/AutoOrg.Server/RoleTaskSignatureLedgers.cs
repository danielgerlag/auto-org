using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using Npgsql;

namespace AutoOrg.Server;

public static class RoleTaskSignatureLedgers
{
    public static IRoleTaskSignatureLedger? Create(OrgRuntimeConfig config, string scope)
    {
        var binding = config.ActorBinding;
        return string.Equals(binding?.Backend, "postgres", StringComparison.OrdinalIgnoreCase)
            ? new PostgresRoleTaskSignatureLedger(PostgresConnectionSource.ForBinding(binding!.Options, "role_tasks.postgres"), scope)
            : null;
    }
}

/// <summary>
/// Used role task signatures in <c>autoorg_consumed_role_task_signatures</c>, kept until the response's expiry.
/// Expiry is compared with the database clock so every replica agrees.
/// </summary>
public sealed class PostgresRoleTaskSignatureLedger : IRoleTaskSignatureLedger
{
    private readonly PostgresConnectionSource _db;
    private readonly string _scope;

    public PostgresRoleTaskSignatureLedger(PostgresConnectionSource db, string scope)
    {
        _db = db;
        _scope = scope;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_consumed_role_task_signatures (
                scope TEXT NOT NULL,
                signature TEXT NOT NULL,
                retain_until TIMESTAMPTZ NOT NULL,
                holder TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (scope, signature)
            );
            """);
    }

    public bool TryRecord(string signature, string holder, DateTimeOffset retainUntil, DateTimeOffset now)
    {
        using var conn = _db.OpenConnection();
        using (var prune = new NpgsqlCommand(
            "DELETE FROM autoorg_consumed_role_task_signatures WHERE scope = @s AND retain_until <= NOW()", conn))
        {
            prune.Parameters.AddWithValue("s", _scope);
            prune.ExecuteNonQuery();
        }
        using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_consumed_role_task_signatures (scope, signature, retain_until, holder)
            VALUES (@s, @sig, @until, @holder)
            ON CONFLICT (scope, signature) DO UPDATE SET retain_until = EXCLUDED.retain_until, holder = EXCLUDED.holder
                WHERE autoorg_consumed_role_task_signatures.retain_until <= NOW()
                   OR autoorg_consumed_role_task_signatures.holder = EXCLUDED.holder
            RETURNING 1
            """, conn);
        cmd.Parameters.AddWithValue("s", _scope);
        cmd.Parameters.AddWithValue("sig", signature);
        cmd.Parameters.AddWithValue("until", retainUntil);
        cmd.Parameters.AddWithValue("holder", holder);
        return cmd.ExecuteScalar() is not null;
    }

    public bool Contains(string signature, DateTimeOffset now)
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand(
            "SELECT 1 FROM autoorg_consumed_role_task_signatures WHERE scope = @s AND signature = @sig AND retain_until > NOW()", conn);
        cmd.Parameters.AddWithValue("s", _scope);
        cmd.Parameters.AddWithValue("sig", signature);
        return cmd.ExecuteScalar() is not null;
    }
}
