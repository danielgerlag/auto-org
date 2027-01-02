using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using Npgsql;

namespace AutoOrg.Server;

/// <summary>The hosted server's database: one <see cref="IHostStore"/> per person, shared by every replica.</summary>
internal sealed class HostedDatabase : IHostedAccountStore
{
    /// <summary>Not a person: what is known before somebody has signed in.</summary>
    public const string Everyone = "";
    public const string AuditLog = "audit";

    public PostgresConnectionSource Db { get; }
    private readonly PostgresConnectionSource _locks;
    private readonly IHostSealer _sealer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _queues = new(StringComparer.Ordinal);
    /// <summary>Tells apart the history written by each running process.</summary>
    public string Writer { get; } = Guid.NewGuid().ToString("N");

    public HostedDatabase(IReadOnlyDictionary<string, string> settings, IHostSealer sealer)
    {
        Db = PostgresConnectionSource.ForBinding(settings, "the hosted server");
        // Apart from the main pool: work done while holding one of these locks needs connections and locks of its own.
        _locks = PostgresConnectionSource.ForBinding(new Dictionary<string, string>(settings) { ["max_pool_size"] = "16", ["max_pool_waiters"] = "500", ["pool_timeout_sec"] = "30" },
            "the hosted server's locks");
        _sealer = sealer;
        PostgresPersistence.ExecuteSchemaDdl(Db, $"""
            CREATE TABLE IF NOT EXISTS autoorg_host_people (
                owner TEXT PRIMARY KEY,
                issuer TEXT NOT NULL,
                subject TEXT NOT NULL,
                name TEXT NOT NULL DEFAULT '',
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                UNIQUE (issuer, subject)
            );
            CREATE SEQUENCE IF NOT EXISTS autoorg_host_version;
            CREATE TABLE IF NOT EXISTS autoorg_host_documents (
                owner TEXT NOT NULL,
                name TEXT NOT NULL,
                json TEXT NOT NULL,
                version BIGINT NOT NULL DEFAULT nextval('autoorg_host_version'),
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (owner, name)
            );
            CREATE TABLE IF NOT EXISTS autoorg_host_once (
                owner TEXT NOT NULL,
                id TEXT NOT NULL,
                sealed TEXT NOT NULL,
                expires_at TIMESTAMPTZ NOT NULL,
                PRIMARY KEY (owner, id)
            );
            CREATE TABLE IF NOT EXISTS autoorg_host_log (
                id BIGSERIAL PRIMARY KEY,
                owner TEXT NOT NULL,
                log TEXT NOT NULL,
                writer TEXT NOT NULL,
                line TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE INDEX IF NOT EXISTS idx_autoorg_host_log ON autoorg_host_log (owner, log, id);
            CREATE OR REPLACE FUNCTION autoorg_host_log_keep() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'The audit log can only be added to.'; END $$;
            CREATE OR REPLACE TRIGGER autoorg_host_log_keep_rows BEFORE UPDATE OR DELETE ON autoorg_host_log
                FOR EACH ROW WHEN (OLD.log = '{AuditLog}') EXECUTE FUNCTION autoorg_host_log_keep();
            CREATE OR REPLACE TRIGGER autoorg_host_log_keep_table BEFORE TRUNCATE ON autoorg_host_log
                FOR EACH STATEMENT EXECUTE FUNCTION autoorg_host_log_keep();
            """);
        Actors = new PostgresActorStateStore(Db);
        Reminders = new PostgresReminderStore(Db);
        Threads = new PostgresAgentThreadStore(Db);
    }

    /// <summary>The people who have a document with a name like this.</summary>
    public IReadOnlyList<string> OwnersWith(string prefix)
        => Run("SELECT DISTINCT owner FROM autoorg_host_documents WHERE STARTS_WITH(name, @p) AND owner <> @e", c => Rows(c, r => r.GetString(0)), ("p", prefix), ("e", Everyone));

    public IHostStore For(string owner) => new Store(this, owner);

    internal T Run<T>(string sql, Func<NpgsqlCommand, T> run, params (string Name, object Value)[] values)
    {
        using var connection = Db.OpenConnection();
        using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return run(command);
    }

    private int Execute(string sql, params (string Name, object Value)[] values) => Run(sql, c => c.ExecuteNonQuery(), values);

    internal static List<T> Rows<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read)
    {
        var rows = new List<T>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }


    public IActorStateStore Actors { get; }
    public IReminderStore Reminders { get; }
    public IAgentThreadStore Threads { get; }
    public IOrgRegistryStore Registry() => new PostgresOrgRegistryStore(Db);
    public IDeferredRoleTaskStore Tasks() => new PostgresDeferredRoleTaskStore(Db);

    public HostedPerson Recognize(string key, string issuer, string subject, string? name)
        => Run("""
            INSERT INTO autoorg_host_people (owner, issuer, subject, name) VALUES (@k, @i, @s, COALESCE(NULLIF(@n, ''), @s))
            ON CONFLICT (issuer, subject) DO UPDATE SET name = COALESCE(NULLIF(@n, ''), autoorg_host_people.name)
            RETURNING owner, issuer, subject, name
            """, Read, ("k", key), ("i", issuer), ("s", subject), ("n", name ?? "")).Single();

    public IReadOnlyList<HostedPerson> People() => Run("SELECT owner, issuer, subject, name FROM autoorg_host_people ORDER BY created_at", Read);

    private static List<HostedPerson> Read(Npgsql.NpgsqlCommand command)
        => HostedDatabase.Rows(command, r => new HostedPerson(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));

    public IReadOnlyList<string> SecretOwners()
        => Run("SELECT DISTINCT owner FROM autoorg_host_documents WHERE STARTS_WITH(name, 'secret-values/')", c => Rows(c, r => r.GetString(0)));

    public long LastId() => Run("SELECT COALESCE(MAX(id), 0) FROM autoorg_host_log", c => (long)c.ExecuteScalar()!);

    private List<(long Id, string Log, string Line)> History(string where, params (string, object)[] values)
        => Run($"SELECT id, log, line FROM autoorg_host_log WHERE {where}", c => HostedDatabase.Rows(c, r => (Id: r.GetInt64(0), Log: r.GetString(1), Line: r.GetString(2))), values);

    public List<(long Id, string Log, string Line)> Restore(string owner, string log, int limit)
        => History("owner = @o AND log = @l ORDER BY id DESC LIMIT @m", ("o", owner), ("l", log), ("m", limit));

    public List<(long Id, string Log, string Line)> Follow(long after, string prefix, int limit)
        => History("id > @last AND writer <> @me AND STARTS_WITH(log, @prefix) AND created_at > NOW() - INTERVAL '30 seconds' ORDER BY id LIMIT @m",
            ("last", after), ("me", Writer), ("prefix", prefix), ("m", limit));

    public void Import(string owner, string log, string[] lines)
        => Run("""
            INSERT INTO autoorg_host_log (owner, log, writer, line) SELECT @o, @l, @w, t FROM UNNEST(@t) AS rows(t)
            WHERE NOT EXISTS (SELECT 1 FROM autoorg_host_log WHERE owner = @o AND log = @l)
            """, c => c.ExecuteNonQuery(), ("o", owner), ("l", log), ("w", Writer), ("t", lines));

    public async Task AppendAsync(List<(string Owner, string Log, string Line)> batch, int? keep, CancellationToken stopping)
    {
        await using var connection = await Db.OpenConnectionAsync(stopping).ConfigureAwait(false);
        await using var insert = new NpgsqlCommand("INSERT INTO autoorg_host_log (owner, log, writer, line) SELECT o, l, @w, t FROM UNNEST(@o, @l, @t) AS rows(o, l, t)", connection);
        insert.Parameters.AddWithValue("w", Writer);
        insert.Parameters.AddWithValue("o", batch.Select(b => b.Owner).ToArray());
        insert.Parameters.AddWithValue("l", batch.Select(b => b.Log).ToArray());
        insert.Parameters.AddWithValue("t", batch.Select(b => b.Line).ToArray());
        await insert.ExecuteNonQueryAsync(stopping).ConfigureAwait(false);
        if (keep is null) return;
        foreach (var (owner, log) in batch.Select(b => (b.Owner, b.Log)).Distinct())
            Run("""
                DELETE FROM autoorg_host_log WHERE owner = @o AND log = @l
                  AND id < (SELECT id FROM autoorg_host_log WHERE owner = @o AND log = @l ORDER BY id DESC OFFSET @k LIMIT 1)
                """, c => c.ExecuteNonQuery(), ("o", owner), ("l", log), ("k", keep.Value));
    }

    private sealed class Store(HostedDatabase database, string owner) : IHostStore
    {
        private static StoredDocument Document(NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt64(2).ToString(System.Globalization.CultureInfo.InvariantCulture));

        public StoredDocument? Read(string name)
            => database.Run("SELECT name, json, version FROM autoorg_host_documents WHERE owner = @o AND name = @n", c => Rows(c, Document).FirstOrDefault(), ("o", owner), ("n", name));

        public bool TryWrite(string name, string json, string? expected) => expected is null
            ? database.Execute("INSERT INTO autoorg_host_documents (owner, name, json) VALUES (@o, @n, @j) ON CONFLICT DO NOTHING", ("o", owner), ("n", name), ("j", json)) == 1
            : database.Execute("""
                UPDATE autoorg_host_documents SET json = @j, version = nextval('autoorg_host_version'), updated_at = NOW()
                WHERE owner = @o AND name = @n AND version = @v
                """, ("o", owner), ("n", name), ("j", json), ("v", long.Parse(expected, System.Globalization.CultureInfo.InvariantCulture))) == 1;

        public void Delete(string name) => database.Execute("DELETE FROM autoorg_host_documents WHERE owner = @o AND name = @n", ("o", owner), ("n", name));

        public IReadOnlyList<StoredDocument> List(string prefix)
            => database.Run("SELECT name, json, version FROM autoorg_host_documents WHERE owner = @o AND STARTS_WITH(name, @p) ORDER BY name", c => Rows(c, Document), ("o", owner), ("p", prefix));

        public void Append(string log, string line)
            => database.Execute("INSERT INTO autoorg_host_log (owner, log, writer, line) VALUES (@o, @l, @w, @t)", ("o", owner), ("l", log), ("w", database.Writer), ("t", line));

        public IReadOnlyList<string> ReadLog(string log, int limit)
            => database.Run("SELECT line FROM (SELECT id, line FROM autoorg_host_log WHERE owner = @o AND log = @l ORDER BY id DESC LIMIT @m) newest ORDER BY id",
                c => Rows(c, r => r.GetString(0)), ("o", owner), ("l", log), ("m", limit));

        private string Purpose(string id) => $"{owner}\nonce\n{id}";

        public void Keep(string id, string value, TimeSpan lifetime)
            => database.Execute("""
                DELETE FROM autoorg_host_once WHERE expires_at < NOW();
                INSERT INTO autoorg_host_once (owner, id, sealed, expires_at) VALUES (@o, @i, @s, NOW() + @t)
                ON CONFLICT (owner, id) DO UPDATE SET sealed = EXCLUDED.sealed, expires_at = EXCLUDED.expires_at
                """, ("o", owner), ("i", id), ("s", database._sealer.Seal(value, Purpose(id))), ("t", lifetime));

        public string? Take(string id)
            => database.Run("DELETE FROM autoorg_host_once WHERE owner = @o AND id = @i RETURNING sealed, expires_at >= NOW()",
                c => Rows(c, r => r.GetBoolean(1) ? r.GetString(0) : null).FirstOrDefault(), ("o", owner), ("i", id)) is { } found
                ? database._sealer.Open(found, Purpose(id)) : null;

        public async Task<IAsyncDisposable> LockAsync(string name, CancellationToken ct)
        {
            // Those who wait for the same lock in this process do it here, and only the first of them takes a connection.
            var queue = database._queues.GetOrAdd($"{owner}\n{name}", _ => new SemaphoreSlim(1, 1));
            await queue.WaitAsync(ct).ConfigureAwait(false);
            try { return new Turn(await PostgresPersistence.LockAsync(database._locks, "host", owner, name, ct).ConfigureAwait(false), queue); }
            catch
            {
                queue.Release();
                throw;
            }
        }

        private sealed class Turn(IAsyncDisposable held, SemaphoreSlim queue) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                try { await held.DisposeAsync().ConfigureAwait(false); }
                finally { queue.Release(); }
            }
        }
    }
}
