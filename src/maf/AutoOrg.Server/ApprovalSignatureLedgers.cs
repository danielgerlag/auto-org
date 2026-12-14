using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using Npgsql;

namespace AutoOrg.Server;

public static class ApprovalSignatureLedgers
{
    /// <summary>
    /// The shared ledger for the org's actor backend: a Postgres table when actors live in Postgres, so used
    /// signatures stay refused across restarts and replicas. Other backends return null (process-local ledger).
    /// </summary>
    public static IApprovalSignatureLedger? Create(OrgRuntimeConfig config, string scope)
    {
        var binding = config.ActorBinding;
        return string.Equals(binding?.Backend, "postgres", StringComparison.OrdinalIgnoreCase)
            ? new PostgresApprovalSignatureLedger(PostgresConnectionSource.ForBinding(binding!.Options, "approvals.postgres"), scope)
            : null;
    }
}

/// <summary>
/// Used approval signatures in <c>autoorg_consumed_approvals</c>, kept until the decision's expiry.
/// Expiry is compared with the database clock so every replica agrees.
/// </summary>
public sealed class PostgresApprovalSignatureLedger : IApprovalSignatureLedger
{
    private readonly PostgresConnectionSource _db;
    private readonly string _scope;

    public PostgresApprovalSignatureLedger(PostgresConnectionSource db, string scope)
    {
        _db = db;
        _scope = scope;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_consumed_approvals (
                scope TEXT NOT NULL,
                signature TEXT NOT NULL,
                retain_until TIMESTAMPTZ NOT NULL,
                holder TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (scope, signature)
            );
            ALTER TABLE autoorg_consumed_approvals ADD COLUMN IF NOT EXISTS holder TEXT NOT NULL DEFAULT '';
            """);
    }

    public bool TryRecord(string signature, string holder, DateTimeOffset retainUntil, DateTimeOffset now)
    {
        using var conn = _db.CreateConnection();
        conn.Open();
        using (var prune = new NpgsqlCommand(
            "DELETE FROM autoorg_consumed_approvals WHERE scope = @s AND retain_until <= NOW()", conn))
        {
            prune.Parameters.AddWithValue("s", _scope);
            prune.ExecuteNonQuery();
        }
        using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_consumed_approvals (scope, signature, retain_until, holder)
            VALUES (@s, @sig, @until, @holder)
            ON CONFLICT (scope, signature) DO UPDATE SET retain_until = EXCLUDED.retain_until, holder = EXCLUDED.holder
                WHERE autoorg_consumed_approvals.retain_until <= NOW()
                   OR autoorg_consumed_approvals.holder = EXCLUDED.holder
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
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = new NpgsqlCommand(
            "SELECT 1 FROM autoorg_consumed_approvals WHERE scope = @s AND signature = @sig AND retain_until > NOW()", conn);
        cmd.Parameters.AddWithValue("s", _scope);
        cmd.Parameters.AddWithValue("sig", signature);
        return cmd.ExecuteScalar() is not null;
    }
}
