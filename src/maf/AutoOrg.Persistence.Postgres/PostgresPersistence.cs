using System.Diagnostics;
using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Npgsql;

namespace AutoOrg.Persistence.Postgres;

public static class PostgresPersistence
{
    public static void Register() => Register(RuntimeProviders.Global);

    // Stores are found by name alone, so organizations that share a database need a `scope`.
    private static string Scoped(string storeName, MemoryBindingEntry binding) => binding.Options?.GetValueOrDefault("scope") is { Length: > 0 } scope ? $"{scope}::{storeName}" : storeName;

    public static void Register(RuntimeProviders providers)
    {
        RegisterStores(providers);
        RegisterPgvector(providers);
    }

    public static void RegisterPgvector(RuntimeProviders providers)
    {
        providers.RegisterMemory("postgres_pgvector", (storeName, _, binding, _, embedder) =>
        {
            var dims = binding.Options is not null && binding.Options.TryGetValue("dimensions", out var ds) && int.TryParse(ds, out var d) ? d : 1536;
            return new PostgresPgVectorMemoryBackend(Scoped(storeName, binding), PostgresConnectionSource.ForBinding(binding.Options, "postgres_pgvector"), embedder, binding.Deployment, dims);
        });
    }

    public static void RegisterStores(RuntimeProviders providers)
    {
        providers.RegisterMemory("postgres_kv", (storeName, kind, binding, _, _) =>
            new PostgresKvMemoryBackend(Scoped(storeName, binding), kind, PostgresConnectionSource.ForBinding(binding.Options, "postgres_kv")));

        providers.RegisterMemory("postgres_log", (storeName, _, binding, _, _) =>
            new PostgresHashLogMemoryBackend(Scoped(storeName, binding), PostgresConnectionSource.ForBinding(binding.Options, "postgres_log")));

        providers.RegisterActor("postgres", (binding, _) =>
            new PostgresActorStateStore(PostgresConnectionSource.ForBinding(binding.Options, "actors.postgres")));

        providers.RegisterReminder("postgres", (binding, _) =>
            new PostgresReminderStore(PostgresConnectionSource.ForBinding(binding.Options, "reminders.postgres")));

        providers.RegisterInbox("postgres", (binding, _) =>
            new PostgresInboxStore(PostgresConnectionSource.ForBinding(binding.Options, "inbox.postgres")));

        providers.RegisterThread("postgres", (binding, _) =>
        {
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
            return new PostgresAgentThreadStore(PostgresConnectionSource.ForBinding(binding.Options, "threads.postgres"), ttl);
        });
    }

    /// <summary>
    /// Creates what a store needs. Other processes can be using the tables already, and this waits for locks they hold. It
    /// gives up before the server looks for deadlocks (after a second) and tries again: the server might end their work instead.
    /// </summary>
    public static void ExecuteSchemaDdl(PostgresConnectionSource db, string ddl)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var conn = db.OpenConnection();
                using var tx = conn.BeginTransaction();
                using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('autoorg:schema_ddl')); SET LOCAL lock_timeout = '400ms'", conn, tx))
                    lockCmd.ExecuteNonQuery();
                using (var cmd = new NpgsqlCommand(ddl, conn, tx))
                    cmd.ExecuteNonQuery();
                tx.Commit();
                return;
            }
            catch (PostgresException ex) when (attempt < 30 && ex.SqlState is (PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected))
            {
                Thread.Sleep(Random.Shared.Next(50, 400));
            }
        }
    }

    /// <summary>One holder at a time across every process on this database. Released when its connection ends, whatever ends it.</summary>
    public static async Task<IAsyncDisposable> LockAsync(PostgresConnectionSource db, string kind, string name, string key, CancellationToken ct)
        => await PostgresTurnLock.AcquireAsync(db, kind, name, key, ct).ConfigureAwait(false);

    public static string NormalizeConnectionString(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        var uri = new Uri(trimmed);
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'))
        };
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            b.Username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1) b.Password = Uri.UnescapeDataString(parts[1]);
        }
        return b.ConnectionString;
    }
}

public sealed class PostgresKvMemoryBackend : IMemoryStoreBackend
{
    private readonly PostgresConnectionSource _db;
    public string StoreName { get; }
    public MemoryKind Kind { get; }
    public string BackendDescription => $"postgres_kv ({StoreName})";
    public string Capabilities => "durable PostgreSQL; quarantined proposals; atomic transactional curation";

    public PostgresKvMemoryBackend(string storeName, MemoryKind kind, string connectionString)
        : this(storeName, kind, PostgresConnectionSource.ForConnectionString(connectionString)) { }

    public PostgresKvMemoryBackend(string storeName, MemoryKind kind, PostgresConnectionSource db)
    {
        StoreName = storeName;
        Kind = kind;
        _db = db;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_memory_kv (
                store_name TEXT NOT NULL,
                entry_key TEXT NOT NULL,
                content TEXT NOT NULL,
                author TEXT NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (store_name, entry_key)
            );
            CREATE TABLE IF NOT EXISTS autoorg_memory_staged (
                id BIGSERIAL PRIMARY KEY,
                store_name TEXT NOT NULL,
                author TEXT NOT NULL,
                content TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """);
    }

    public IReadOnlyList<string> ReadAll()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT entry_key, content FROM autoorg_memory_kv WHERE store_name = @s ORDER BY entry_key", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(Kind == MemoryKind.Kv ? $"{r.GetString(0)}={r.GetString(1)}" : r.GetString(1));
        return list;
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        if (topK <= 0) return [];
        if (Kind == MemoryKind.Kv)
        {
            using var conn = _db.OpenConnection();
            using var cmd = new NpgsqlCommand("SELECT content FROM autoorg_memory_kv WHERE store_name=@s AND entry_key=@k", conn);
            cmd.Parameters.AddWithValue("s", StoreName); cmd.Parameters.AddWithValue("k", queryText.Trim());
            if (cmd.ExecuteScalar() is string content) return [$"{queryText.Trim()}={content}"];
        }
        return ReadAll().OrderByDescending(c => LexicalSimilarity.Score(queryText, c)).Take(topK).ToList();
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_memory_kv (store_name, entry_key, content, author, updated_at)
            VALUES (@s, @k, @c, @a, NOW())
            ON CONFLICT (store_name, entry_key) DO UPDATE SET content = EXCLUDED.content, author = EXCLUDED.author, updated_at = NOW()
            """, conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.Parameters.AddWithValue("k", string.IsNullOrWhiteSpace(key) ? Guid.NewGuid().ToString("N") : key);
        cmd.Parameters.AddWithValue("c", content);
        cmd.Parameters.AddWithValue("a", author);
        cmd.ExecuteNonQuery();
    }

    public void Propose(string content, string author)
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (@s, @a, @c)", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.Parameters.AddWithValue("a", author);
        cmd.Parameters.AddWithValue("c", content);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT author, content FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        var list = new List<(string, string)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    public void ClearStaged()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("DELETE FROM autoorg_memory_staged WHERE store_name = @s", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.ExecuteNonQuery();
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        var staged = new List<(long Id, string Author, string Entry)>();
        using (var conn = _db.OpenConnection())
        {
            using var cmd = new NpgsqlCommand("SELECT id, author, content FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id", conn);
            cmd.Parameters.AddWithValue("s", StoreName);
            using var r = cmd.ExecuteReader();
            while (r.Read()) staged.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        int promoted = 0;
        foreach (var (id, author, entry) in staged)
        {
            var accepted = filter is null || filter(entry);
            promoted += CurateProposal(id, accepted);
        }
        return promoted;
    }

    private int CurateProposal(long id, bool promote)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var select = new NpgsqlCommand("SELECT author,content FROM autoorg_memory_staged WHERE store_name=@s AND id=@id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("s", StoreName); select.Parameters.AddWithValue("id", id);
        string author, entry;
        using (var reader = select.ExecuteReader())
        {
            if (!reader.Read()) return 0;
            author = reader.GetString(0); entry = reader.GetString(1);
        }
        if (promote)
        {
            using var insert = new NpgsqlCommand("""
                INSERT INTO autoorg_memory_kv(store_name,entry_key,content,author) VALUES(@s,@k,@c,@a)
                ON CONFLICT(store_name,entry_key) DO UPDATE SET content=EXCLUDED.content,author=EXCLUDED.author
                """, conn, tx);
            insert.Parameters.AddWithValue("s", StoreName); insert.Parameters.AddWithValue("k", $"proposal_{id}");
            insert.Parameters.AddWithValue("c", entry); insert.Parameters.AddWithValue("a", author);
            insert.ExecuteNonQuery();
        }
        using var delete = new NpgsqlCommand("DELETE FROM autoorg_memory_staged WHERE id=@id", conn, tx);
        delete.Parameters.AddWithValue("id", id); delete.ExecuteNonQuery();
        tx.Commit();
        return promote ? 1 : 0;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        if (index < 0) return 0;
        using var conn = _db.OpenConnection();
        long? rowId = null;
        using (var sel = new NpgsqlCommand("SELECT id FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id OFFSET @off LIMIT 1", conn))
        {
            sel.Parameters.AddWithValue("s", StoreName);
            sel.Parameters.AddWithValue("off", index);
            using var r = sel.ExecuteReader();
            if (r.Read()) rowId = r.GetInt64(0);
        }
        return rowId is null ? 0 : CurateProposal(rowId.Value, promote);
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        using var conn = _db.OpenConnection();
        long? rowId = null;
        using (var sel = new NpgsqlCommand("SELECT id FROM autoorg_memory_staged WHERE store_name = @s AND content = @c ORDER BY id LIMIT 1", conn))
        {
            sel.Parameters.AddWithValue("s", StoreName);
            sel.Parameters.AddWithValue("c", entry);
            using var r = sel.ExecuteReader();
            if (r.Read()) rowId = r.GetInt64(0);
        }
        if (rowId is not null) return CurateProposal(rowId.Value, true);
        WriteOrAppend(null, entry, curator);
        return 1;
    }
}

public sealed class PostgresHashLogMemoryBackend : IMemoryStoreBackend
{
    private readonly PostgresConnectionSource _db;
    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Log;
    public string BackendDescription => $"postgres_log ({StoreName})";
    public string Capabilities => "durable append-only hash log; no proposals; latest-N chronological retrieval";

    public PostgresHashLogMemoryBackend(string storeName, string connectionString)
        : this(storeName, PostgresConnectionSource.ForConnectionString(connectionString)) { }

    public PostgresHashLogMemoryBackend(string storeName, PostgresConnectionSource db)
    {
        StoreName = storeName;
        _db = db;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_audit_log (
                id BIGSERIAL PRIMARY KEY,
                store_name TEXT NOT NULL,
                author TEXT NOT NULL,
                content TEXT NOT NULL,
                prev_hash TEXT NOT NULL,
                entry_hash TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """);
    }

    public IReadOnlyList<string> ReadAll()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT content FROM autoorg_audit_log WHERE store_name = @s ORDER BY id", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
        => topK <= 0 ? [] : ReadAll().TakeLast(topK).ToList();

    public void WriteOrAppend(string? key, string content, string author)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext(@s))", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("s", StoreName);
            lockCmd.ExecuteNonQuery();
        }
        string prev = "GENESIS";
        using (var lastCmd = new NpgsqlCommand("SELECT entry_hash FROM autoorg_audit_log WHERE store_name = @s ORDER BY id DESC LIMIT 1", conn, tx))
        {
            lastCmd.Parameters.AddWithValue("s", StoreName);
            if (lastCmd.ExecuteScalar() is string s) prev = s;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{prev}|{author}|{content}"))).ToLowerInvariant();
        using (var ins = new NpgsqlCommand("INSERT INTO autoorg_audit_log (store_name, author, content, prev_hash, entry_hash) VALUES (@s, @a, @c, @p, @h)", conn, tx))
        {
            ins.Parameters.AddWithValue("s", StoreName);
            ins.Parameters.AddWithValue("a", author);
            ins.Parameters.AddWithValue("c", content);
            ins.Parameters.AddWithValue("p", prev);
            ins.Parameters.AddWithValue("h", hash);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public bool VerifyHashChain()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT author, content, prev_hash, entry_hash FROM autoorg_audit_log WHERE store_name = @s ORDER BY id", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        string expectedPrev = "GENESIS";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var author = r.GetString(0);
            var content = r.GetString(1);
            var prev = r.GetString(2);
            var hash = r.GetString(3);
            if (prev != expectedPrev) return false;
            var computed = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{prev}|{author}|{content}"))).ToLowerInvariant();
            if (hash != computed) return false;
            expectedPrev = hash;
        }
        return true;
    }

    public void Propose(string content, string author) => throw new InvalidOperationException("Append-only log does not support staging proposals.");
    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() => [];
    public void ClearStaged() { }
    public int CurateStaged(Func<string, bool>? filter = null) => 0;
}

public sealed class PostgresPgVectorMemoryBackend : IMemoryStoreBackend
{
    private readonly PostgresConnectionSource _db;
    private readonly Func<string, string, float[]?>? _embedder;
    private readonly string? _deployment;
    private readonly int _dims;

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Semantic;
    public string BackendDescription => $"postgres_pgvector ({StoreName}, dims={_dims})";
    public string Capabilities => "durable pgvector; quarantined proposals; atomic transactional curation; configured embedding failures raise; deterministic offline vectors";

    public PostgresPgVectorMemoryBackend(string storeName, string connectionString, Func<string, string, float[]?>? embedder = null, string? deployment = null, int dimensions = 1536)
        : this(storeName, PostgresConnectionSource.ForConnectionString(connectionString), embedder, deployment, dimensions) { }

    public PostgresPgVectorMemoryBackend(string storeName, PostgresConnectionSource db, Func<string, string, float[]?>? embedder = null, string? deployment = null, int dimensions = 1536)
    {
        StoreName = storeName;
        _db = db;
        _embedder = embedder;
        _deployment = deployment;
        if (dimensions <= 0) throw new ArgumentOutOfRangeException(nameof(dimensions), "Embedding dimensions must be positive.");
        _dims = dimensions;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE IF NOT EXISTS autoorg_memory_vectors (
                id BIGSERIAL PRIMARY KEY,
                store_name TEXT NOT NULL,
                entry_key TEXT NOT NULL,
                content TEXT NOT NULL,
                author TEXT NOT NULL,
                embedding vector,
                UNIQUE (store_name, content)
            );
            CREATE TABLE IF NOT EXISTS autoorg_memory_staged (
                id BIGSERIAL PRIMARY KEY,
                store_name TEXT NOT NULL,
                author TEXT NOT NULL,
                content TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<string> ReadAll()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT content FROM autoorg_memory_vectors WHERE store_name = @s ORDER BY id", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
    {
        if (topK <= 0) return [];
        var vec = TryEmbed(queryText) ?? DeterministicLocalVector(queryText, _dims);
        var vecLit = FormatVector(vec);
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand(
            "SELECT content FROM autoorg_memory_vectors WHERE store_name = @s AND embedding IS NOT NULL ORDER BY embedding <=> @v::vector, id LIMIT @k",
            conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.Parameters.AddWithValue("v", vecLit);
        cmd.Parameters.AddWithValue("k", topK);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        var vec = TryEmbed(content) ?? DeterministicLocalVector(content, _dims);
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_memory_vectors (store_name, entry_key, content, author, embedding)
            VALUES (@s, @k, @c, @a, @v::vector)
            ON CONFLICT (store_name, content) DO NOTHING
            """, conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.Parameters.AddWithValue("k", string.IsNullOrWhiteSpace(key) ? Guid.NewGuid().ToString("N") : key);
        cmd.Parameters.AddWithValue("c", content);
        cmd.Parameters.AddWithValue("a", author);
        cmd.Parameters.AddWithValue("v", FormatVector(vec));
        cmd.ExecuteNonQuery();
    }

    public void Propose(string content, string author)
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (@s, @a, @c)", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.Parameters.AddWithValue("a", author);
        cmd.Parameters.AddWithValue("c", content);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT author, content FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        var list = new List<(string, string)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    public void ClearStaged()
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("DELETE FROM autoorg_memory_staged WHERE store_name = @s", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.ExecuteNonQuery();
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        var staged = new List<(long Id, string Author, string Entry)>();
        using (var conn = _db.OpenConnection())
        {
            using var cmd = new NpgsqlCommand("SELECT id, author, content FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id", conn);
            cmd.Parameters.AddWithValue("s", StoreName);
            using var r = cmd.ExecuteReader();
            while (r.Read()) staged.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        int promoted = 0;
        foreach (var (id, author, entry) in staged)
        {
            var accepted = filter is null || filter(entry);
            promoted += CurateProposal(id, accepted);
        }
        return promoted;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        if (index < 0) return 0;
        long? rowId = null;
        string author = "", entry = "";
        using (var conn = _db.OpenConnection())
        {
            using var sel = new NpgsqlCommand("SELECT id, author, content FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id OFFSET @off LIMIT 1", conn);
            sel.Parameters.AddWithValue("s", StoreName);
            sel.Parameters.AddWithValue("off", index);
            using var r = sel.ExecuteReader();
            if (r.Read()) { rowId = r.GetInt64(0); author = r.GetString(1); entry = r.GetString(2); }
        }
        return rowId is null ? 0 : CurateProposal(rowId.Value, promote);
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        long? rowId = null;
        string author = curator;
        using (var conn = _db.OpenConnection())
        {
            using var sel = new NpgsqlCommand("SELECT id, author FROM autoorg_memory_staged WHERE store_name = @s AND content = @c ORDER BY id LIMIT 1", conn);
            sel.Parameters.AddWithValue("s", StoreName);
            sel.Parameters.AddWithValue("c", entry);
            using var r = sel.ExecuteReader();
            if (r.Read()) { rowId = r.GetInt64(0); author = r.GetString(1); }
        }
        if (rowId is not null)
            return CurateProposal(rowId.Value, true);
        WriteOrAppend(null, entry, author);
        return 1;
    }

    private int CurateProposal(long id, bool promote)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var select = new NpgsqlCommand("SELECT author,content FROM autoorg_memory_staged WHERE store_name=@s AND id=@id FOR UPDATE", conn, tx);
        select.Parameters.AddWithValue("s", StoreName); select.Parameters.AddWithValue("id", id);
        string author, entry;
        using (var reader = select.ExecuteReader())
        {
            if (!reader.Read()) return 0;
            author = reader.GetString(0); entry = reader.GetString(1);
        }
        if (promote)
        {
            var vector = TryEmbed(entry) ?? DeterministicLocalVector(entry, _dims);
            using var insert = new NpgsqlCommand("""
                INSERT INTO autoorg_memory_vectors(store_name,entry_key,content,author,embedding) VALUES(@s,@k,@c,@a,@v::vector)
                ON CONFLICT(store_name,content) DO NOTHING
                """, conn, tx);
            insert.Parameters.AddWithValue("s", StoreName); insert.Parameters.AddWithValue("k", $"proposal_{id}");
            insert.Parameters.AddWithValue("c", entry); insert.Parameters.AddWithValue("a", author); insert.Parameters.AddWithValue("v", FormatVector(vector));
            insert.ExecuteNonQuery();
        }
        using var delete = new NpgsqlCommand("DELETE FROM autoorg_memory_staged WHERE id=@id", conn, tx);
        delete.Parameters.AddWithValue("id", id); delete.ExecuteNonQuery();
        tx.Commit();
        return promote ? 1 : 0;
    }

    private float[]? TryEmbed(string text)
    {
        if (_embedder is null) return null;
        return EmbeddingPolicy.Validate(_embedder(_deployment ?? "", text), _dims);
    }

    // Deterministic hashed bag-of-tokens embedding fallback when no live Foundry endpoint is configured (e.g. offline emulator tests).
    private static float[] DeterministicLocalVector(string text, int dims)
    {
        var v = new float[dims];
        foreach (var tok in Regex.Matches(text.ToLowerInvariant(), "[a-z0-9_]+").Select(m => m.Value))
        {
            var h = SHA256.HashData(Encoding.UTF8.GetBytes(tok));
            var idx = (int)(BinaryPrimitives.ReadUInt32LittleEndian(h) % (uint)dims);
            v[idx] += 1f;
        }
        float norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0f) for (int i = 0; i < dims; i++) v[i] /= norm;
        else v[0] = 1f;
        return v;
    }

    private static string FormatVector(float[] v)
        => "[" + string.Join(",", v.Select(x => x.ToString("G7", CultureInfo.InvariantCulture))) + "]";
}

// The physical session is the fence. Never reopen a connection for a protected write.
internal sealed class PostgresTurnLock(
    NpgsqlConnection connection, PostgresPoolBudget.LockSlot slot, string lockKey, string kind, long acquired)
    : IAsyncDisposable
{
    public NpgsqlConnection Connection => connection;

    public static async Task<PostgresTurnLock> AcquireAsync(
        PostgresConnectionSource db, string kind, string name, string key, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var lockKey = $"autoorg:{kind}:{name}:{key}";
        try
        {
            var (conn, slot) = await db.OpenLockConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                await using var cmd = new NpgsqlCommand("SELECT pg_advisory_lock(hashtext(@k))", conn);
                cmd.Parameters.AddWithValue("k", lockKey);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return new(conn, slot, lockKey, kind, Stopwatch.GetTimestamp());
            }
            catch
            {
                try { await conn.DisposeAsync().ConfigureAwait(false); }
                finally { slot.Dispose(); }
                throw;
            }
        }
        finally
        {
            PostgresConnectionSource.RecordDuration(OrgTelemetry.DbLockWait, started, kind);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@k))", connection);
            cmd.Parameters.AddWithValue("k", lockKey);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            // A broken session cannot unlock; never return a possibly locked session to the pool.
            if (connection.State == System.Data.ConnectionState.Open) NpgsqlConnection.ClearPool(connection);
        }
        finally
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                slot.Dispose();
                PostgresConnectionSource.RecordDuration(OrgTelemetry.DbLockHold, acquired, kind);
            }
        }
    }
}

public sealed class PostgresActorStateStore : IActorStateStore
{
    private readonly PostgresConnectionSource _db;
    public bool IsDistributed => true;
    public string Capabilities => "durable PostgreSQL; advisory-locked turns; atomic current-record append/ack; leased batch delivery; at-least-once delivery";

    public PostgresActorStateStore(string connectionString)
        : this(PostgresConnectionSource.ForConnectionString(connectionString)) { }

    public PostgresActorStateStore(PostgresConnectionSource db)
    {
        _db = db;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_actors (
                actor_name TEXT NOT NULL,
                actor_key TEXT NOT NULL,
                payload_json JSONB NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (actor_name, actor_key)
            );
            CREATE TABLE IF NOT EXISTS autoorg_outbox_claims (
                actor_name TEXT NOT NULL,
                actor_key TEXT NOT NULL,
                batch_id TEXT NOT NULL,
                claimed_by TEXT NOT NULL,
                claimed_until TIMESTAMPTZ NOT NULL,
                PRIMARY KEY (actor_name, actor_key, batch_id)
            );
            """);
    }

    public async Task<ActorPersistedEntry?> LoadOneAsync(
        string actorName,
        string key,
        ActorDecl actor,
        CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_actors WHERE actor_name = @a AND actor_key = @k", conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return ActorStateCodec.DeserializeEntry(raw, actor);
    }

    public async Task<ActorDeliveryBatch?> LoadPendingBatchAsync(
        string actorName,
        string key,
        ActorDecl actor,
        string batchId,
        CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT b::text
            FROM autoorg_actors,
                 jsonb_array_elements(payload_json->'pending_batches') AS b
            WHERE actor_name = @a AND actor_key = @k
              AND b->>'batch_id' = @id
              AND COALESCE((b->>'dead')::boolean, false) = false
            LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return ActorStateCodec.DeserializeBatch(raw);
    }

    public async Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(
        string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        // Keep the hot path independent of the size of the actor's processed-ID history.
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT b::text
            FROM autoorg_actors,
                 jsonb_array_elements(payload_json->'pending_batches') WITH ORDINALITY AS pending(b, pos)
            WHERE actor_name = @a AND actor_key = @k
              AND b->'effects' @> '[{"kind":"invoke_tool"}]'::jsonb
              AND EXISTS (
                  SELECT 1 FROM jsonb_array_elements(payload_json->'pending_batches') candidate
                  WHERE candidate->>'batch_id' = @id AND COALESCE((candidate->>'dead')::boolean, false) = false)
            ORDER BY pos
            LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : ActorStateCodec.DeserializeBatch(raw);
    }

    public async Task<ActorDeliveryBatch?> LoadExternalOutputBatchHeadAsync(
        string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        // Select only the requested batch or its first qualifying predecessor from one snapshot.
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            WITH pending AS (
                SELECT b, pos,
                       COALESCE((b->>'delivered_through')::int, 0) AS delivered,
                       GREATEST(COALESCE((b->>'delivered_through')::int, 0),
                                COALESCE((b->>'failed_effect')::int, 0)) AS current_index,
                       COALESCE((b->>'dead')::boolean, false) AS dead
                FROM autoorg_actors,
                     jsonb_array_elements(payload_json->'pending_batches') WITH ORDINALITY AS p(b, pos)
                WHERE actor_name = @a AND actor_key = @k
            ), requested AS (
                SELECT * FROM pending WHERE b->>'batch_id' = @id AND NOT dead LIMIT 1
            ), head AS (
                SELECT p.b, p.pos FROM pending p, requested r
                WHERE p.pos <= r.pos
                  AND EXISTS (
                      SELECT 1 FROM jsonb_array_elements(p.b->'effects') WITH ORDINALITY AS e(effect, ordinal)
                      WHERE ordinal > p.delivered
                        AND effect->>'kind' = 'emit' AND effect->'envelope'->>'target' = 'External')
                  AND ((p.b->'effects'->p.current_index->>'kind' = 'emit'
                        AND p.b->'effects'->p.current_index->'envelope'->>'target' = 'External')
                       OR (NOT p.dead AND p.b->>'first_failed_at_utc' IS NULL))
                ORDER BY p.pos LIMIT 1
            )
            SELECT p.b::text FROM pending p, requested r
            WHERE p.pos = CASE
                WHEN EXISTS (
                    SELECT 1 FROM jsonb_array_elements(r.b->'effects') WITH ORDINALITY AS e(effect, ordinal)
                    WHERE ordinal > r.delivered
                      AND effect->>'kind' = 'emit' AND effect->'envelope'->>'target' = 'External')
                THEN COALESCE((SELECT pos FROM head), r.pos)
                ELSE r.pos END
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(raw) ? null : ActorStateCodec.DeserializeBatch(raw);
    }

    public async Task<IAsyncDisposable> AcquireDistributedLockAsync(
        string actorName,
        string key,
        CancellationToken ct = default)
    {
        var handle = await PostgresTurnLock.AcquireAsync(_db, "actor", actorName, key, ct).ConfigureAwait(false);
        return new LockedActor(handle, actorName, key);
    }

    private sealed class LockedActor(PostgresTurnLock handle, string actorName, string key) : IActorTurn
    {
        public Task CommitAsync(ActorInstanceState state, ActorDeliveryBatch? batch, CancellationToken ct)
            => PostgresActorStateStore.CommitAsync(handle.Connection, actorName, key, state, batch, ct);
        public ValueTask DisposeAsync() => handle.DisposeAsync();
    }

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default)
    {
        var list = new List<ActorPersistedEntry>();
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT payload_json::text FROM autoorg_actors WHERE actor_name = ANY(@actors)", conn);
        cmd.Parameters.AddWithValue("actors", actors.Keys.ToArray());
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var entry = ActorStateCodec.DeserializeEntry(r.GetString(0), actors);
            if (entry is not null) list.Add(entry);
        }
        return list;
    }

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        TimeSpan minAge,
        CancellationToken ct = default)
    {
        var list = new List<ActorPersistedEntry>();
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT payload_json::text
            FROM autoorg_actors
            WHERE EXISTS (
                SELECT 1 FROM jsonb_array_elements(payload_json->'pending_batches') batch
                WHERE COALESCE((batch->>'dead')::boolean, false) = false
                  AND (batch->>'created_at_utc')::timestamptz <= NOW() - (@sec * INTERVAL '1 second')
                  AND COALESCE((batch->>'next_attempt_at_utc')::timestamptz, '-infinity') <= NOW()
                  AND NOT EXISTS (
                      SELECT 1 FROM autoorg_outbox_claims c
                      WHERE c.actor_name = autoorg_actors.actor_name AND c.actor_key = autoorg_actors.actor_key
                        AND c.batch_id = batch->>'batch_id' AND c.claimed_until > NOW()))
            """, conn);
        cmd.Parameters.AddWithValue("sec", Math.Max(0, minAge.TotalSeconds));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var entry = ActorStateCodec.DeserializeEntry(r.GetString(0), actors);
            var now = DateTimeOffset.UtcNow;
            if (entry is not null && ActorDeliveryBatch.Recoverable(entry.PendingBatches, now - minAge, now) is { Count: > 0 } batches)
                list.Add(entry with { PendingBatches = batches });
        }
        return list;
    }

    public async Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        var sql = actorPrefix is null
            ? """
              SELECT COUNT(*)::bigint,
                     COALESCE(EXTRACT(EPOCH FROM (NOW() - MIN((b->>'created_at_utc')::timestamptz))), 0)::double precision
              FROM autoorg_actors,
                   LATERAL jsonb_array_elements(payload_json->'pending_batches') AS b
              WHERE jsonb_array_length(payload_json->'pending_batches') > 0
              """
            : """
              SELECT COUNT(*)::bigint,
                     COALESCE(EXTRACT(EPOCH FROM (NOW() - MIN((b->>'created_at_utc')::timestamptz))), 0)::double precision
              FROM autoorg_actors,
                   LATERAL jsonb_array_elements(payload_json->'pending_batches') AS b
              WHERE jsonb_array_length(payload_json->'pending_batches') > 0
                AND STARTS_WITH(actor_name, @pfx)
              """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        if (actorPrefix is not null) cmd.Parameters.AddWithValue("pfx", actorPrefix);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            long count = r.IsDBNull(0) ? 0 : r.GetInt64(0);
            double age = r.IsDBNull(1) ? 0 : Math.Max(0, r.GetDouble(1));
            return new OutboxBacklogStats(count, age);
        }
        return default;
    }

    public async Task CommitAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        ActorDeliveryBatch? batch = null,
        CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await CommitAsync(conn, actorName, key, state, batch, ct).ConfigureAwait(false);
    }

    private static async Task CommitAsync(NpgsqlConnection conn, string actorName, string key,
        ActorInstanceState state, ActorDeliveryBatch? batch, CancellationToken ct)
    {
        var payload = ActorStateCodec.SerializeEntry(new(actorName, key, state, batch is null ? [] : [batch]));
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_actors (actor_name, actor_key, payload_json, updated_at)
            VALUES (@a, @k, @p::jsonb, NOW())
            ON CONFLICT (actor_name, actor_key) DO UPDATE SET payload_json =
                jsonb_set(EXCLUDED.payload_json, '{pending_batches}',
                    autoorg_actors.payload_json->'pending_batches' ||
                    COALESCE((SELECT jsonb_agg(b) FROM jsonb_array_elements(EXCLUDED.payload_json->'pending_batches') b
                        WHERE NOT EXISTS (SELECT 1 FROM jsonb_array_elements(autoorg_actors.payload_json->'pending_batches') old
                            WHERE old->>'batch_id' = b->>'batch_id')), '[]'::jsonb)),
                updated_at = NOW()
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("p", payload);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task AcknowledgeAsync(
        string actorName,
        string key,
        string batchId,
        CancellationToken ct = default)
        => AcknowledgeCoreAsync(actorName, key, batchId, null, ct);

    public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => AcknowledgeCoreAsync(actorName, key, batchId, owner, ct);

    private async Task<bool> AcknowledgeCoreAsync(string actorName, string key, string batchId, string? owner, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            WITH released AS (
                DELETE FROM autoorg_outbox_claims
                WHERE actor_name = @a AND actor_key = @k AND batch_id = @id
                  AND (@unfenced OR (claimed_by = @o AND claimed_until > clock_timestamp()))
                RETURNING 1)
            UPDATE autoorg_actors
            SET payload_json = jsonb_set(payload_json, '{pending_batches}',
                COALESCE((SELECT jsonb_agg(b ORDER BY pos)
                    FROM jsonb_array_elements(payload_json->'pending_batches') WITH ORDINALITY AS pending(b, pos)
                    WHERE b->>'batch_id' <> @id), '[]'::jsonb))
            WHERE actor_name = @a AND actor_key = @k
              AND (@unfenced OR EXISTS (SELECT 1 FROM released))
            RETURNING 1
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        cmd.Parameters.AddWithValue("unfenced", owner is null);
        cmd.Parameters.AddWithValue("o", owner ?? "");
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
        => RecordFailureAsync(actorName, key, batchId, null, failure, ct);

    public Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(
        string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
        => RecordFailureAsync(actorName, key, batchId, owner, failure, ct);

    private async Task<ActorDeliveryBatch?> RecordFailureAsync(
        string actorName, string key, string batchId, string? owner, BatchFailure failure, CancellationToken ct)
    {
        ActorDeliveryBatch? updated = null;
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (owner is not null && !await LockClaimAsync(conn, tx, actorName, key, batchId, owner, ct).ConfigureAwait(false))
            return null;
        string? raw;
        await using (var select = new NpgsqlCommand("SELECT payload_json::text FROM autoorg_actors WHERE actor_name = @a AND actor_key = @k FOR UPDATE", conn, tx))
        {
            select.Parameters.AddWithValue("a", actorName);
            select.Parameters.AddWithValue("k", key);
            raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }
        if (raw is not null)
        {
            var next = ActorStateCodec.RecordBatchFailure(raw, batchId, failure, out updated);
            if (updated is not null)
            {
                await using var upd = new NpgsqlCommand("UPDATE autoorg_actors SET payload_json = @p::jsonb, updated_at = NOW() WHERE actor_name = @a AND actor_key = @k", conn, tx);
                upd.Parameters.AddWithValue("p", next);
                upd.Parameters.AddWithValue("a", actorName);
                upd.Parameters.AddWithValue("k", key);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (updated.Dead)
                {
                    await using var del = new NpgsqlCommand("DELETE FROM autoorg_outbox_claims WHERE actor_name = @a AND actor_key = @k AND batch_id = @id", conn, tx);
                    del.Parameters.AddWithValue("a", actorName);
                    del.Parameters.AddWithValue("k", key);
                    del.Parameters.AddWithValue("id", batchId);
                    await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
    {
        bool requeued = false;
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await LockClaimAsync(conn, tx, actorName, key, batchId, owner, ct).ConfigureAwait(false)) return false;
        string? raw;
        await using (var select = new NpgsqlCommand("SELECT payload_json::text FROM autoorg_actors WHERE actor_name = @a AND actor_key = @k FOR UPDATE", conn, tx))
        {
            select.Parameters.AddWithValue("a", actorName);
            select.Parameters.AddWithValue("k", key);
            raw = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }
        if (raw is not null)
        {
            var next = ActorStateCodec.RequeueBatch(raw, batchId, dead, restartWindow, deliveredThrough, out requeued);
            if (requeued)
            {
                await using var upd = new NpgsqlCommand("UPDATE autoorg_actors SET payload_json = @p::jsonb, updated_at = NOW() WHERE actor_name = @a AND actor_key = @k", conn, tx);
                upd.Parameters.AddWithValue("p", next);
                upd.Parameters.AddWithValue("a", actorName);
                upd.Parameters.AddWithValue("k", key);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return requeued;
    }

    public async Task<bool> TryClaimBatchAsync(
        string actorName,
        string key,
        string batchId,
        string owner,
        TimeSpan lease,
        CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_outbox_claims (actor_name, actor_key, batch_id, claimed_by, claimed_until)
            VALUES (@a, @k, @id, @o, NOW() + (@sec * INTERVAL '1 second'))
            ON CONFLICT (actor_name, actor_key, batch_id) DO UPDATE
                SET claimed_by = EXCLUDED.claimed_by, claimed_until = EXCLUDED.claimed_until
                WHERE autoorg_outbox_claims.claimed_by = EXCLUDED.claimed_by
                   OR autoorg_outbox_claims.claimed_until <= NOW()
            RETURNING 1
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        cmd.Parameters.AddWithValue("o", owner);
        cmd.Parameters.AddWithValue("sec", Math.Max(1, lease.TotalSeconds));
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    public async Task ReleaseBatchClaimAsync(
        string actorName,
        string key,
        string batchId,
        string owner,
        CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            DELETE FROM autoorg_outbox_claims
            WHERE actor_name = @a AND actor_key = @k AND batch_id = @id AND claimed_by = @o
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        cmd.Parameters.AddWithValue("o", owner);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> LockClaimAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string actorName, string key, string batchId, string owner, CancellationToken ct)
    {
        // Lock and revalidate the live claim row so no concurrent lease takeover can commit before the batch update.
        await using (var lockClaim = new NpgsqlCommand("""
            SELECT 1 FROM autoorg_outbox_claims
            WHERE actor_name = @a AND actor_key = @k AND batch_id = @id
              AND claimed_by = @o AND claimed_until > clock_timestamp()
            FOR UPDATE
            """, conn, tx))
        {
            lockClaim.Parameters.AddWithValue("a", actorName);
            lockClaim.Parameters.AddWithValue("k", key);
            lockClaim.Parameters.AddWithValue("id", batchId);
            lockClaim.Parameters.AddWithValue("o", owner);
            return await lockClaim.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
        }
    }

    public async Task<bool> TryCheckpointBatchAsync(
        string actorName,
        string key,
        string batchId,
        string owner,
        int deliveredThrough,
        CancellationToken ct = default)
    {
        if (deliveredThrough < 0) throw new ArgumentOutOfRangeException(nameof(deliveredThrough));
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await LockClaimAsync(conn, tx, actorName, key, batchId, owner, ct).ConfigureAwait(false))
            return false;
        await using var cmd = new NpgsqlCommand("""
            UPDATE autoorg_actors
            SET payload_json = jsonb_set(payload_json, '{pending_batches}',
                COALESCE((SELECT jsonb_agg(
                    CASE WHEN b->>'batch_id' = @id AND COALESCE((b->>'delivered_through')::int, 0) < @cur
                         -- `ActorDeliveryBatch.Advanced` in SQL: the failures go once every effect that failed got through.
                         THEN jsonb_set(b - CASE WHEN COALESCE((b->>'failed_effect')::int, 0) < @cur
                              THEN '{attempts,limited_attempts,last_error,first_failed_at_utc,next_attempt_at_utc,failed_effect,never_sent}'::text[]
                              ELSE '{}'::text[] END,
                                        '{delivered_through}', to_jsonb(@cur))
                         ELSE b END ORDER BY pos
                ) FROM jsonb_array_elements(payload_json->'pending_batches') WITH ORDINALITY AS pending(b, pos)), '[]'::jsonb))
            WHERE actor_name = @a AND actor_key = @k
              AND EXISTS (
                  SELECT 1 FROM jsonb_array_elements(payload_json->'pending_batches') b
                  WHERE b->>'batch_id' = @id
              )
            RETURNING 1
            """, conn, tx);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        cmd.Parameters.AddWithValue("cur", deliveredThrough);
        var updated = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return updated;
    }
}

public sealed class PostgresAgentThreadStore : IAgentThreadStore
{
    private readonly PostgresConnectionSource _db;
    private readonly TimeSpan? _ttl;
    public string BackendDescription => _ttl is { } t ? $"postgres (ttl={t.TotalHours:0.##}h)" : "postgres";
    public string Capabilities => "durable framework-specific session JSON; advisory-locked thread turns; application TTL";

    public PostgresAgentThreadStore(string connectionString, TimeSpan? ttl = null)
        : this(PostgresConnectionSource.ForConnectionString(connectionString), ttl) { }

    public PostgresAgentThreadStore(PostgresConnectionSource db, TimeSpan? ttl = null)
    {
        _db = db;
        _ttl = ttl;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_threads (
                agent_name TEXT NOT NULL,
                thread_key TEXT NOT NULL,
                session_json JSONB NOT NULL,
                saved_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (agent_name, thread_key)
            );
            """);
    }

    public async Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await LoadAsync(conn, agentName, threadKey, ct).ConfigureAwait(false);
    }

    private async Task<JsonElement?> LoadAsync(NpgsqlConnection conn, string agentName, string threadKey, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT session_json::text, saved_at FROM autoorg_threads WHERE agent_name = @a AND thread_key = @k", conn);
        cmd.Parameters.AddWithValue("a", agentName);
        cmd.Parameters.AddWithValue("k", threadKey);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
        var json = r.GetString(0);
        var savedAt = r.GetFieldValue<DateTimeOffset>(1);
        if (_ttl is { } ttl && DateTimeOffset.UtcNow - savedAt > ttl)
        {
            await r.DisposeAsync().ConfigureAwait(false);
            await DeleteAsync(conn, agentName, threadKey, ct).ConfigureAwait(false);
            return null;
        }
        return AgentThreadJson.ParseNormalized(json);
    }

    public async Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await SaveAsync(conn, agentName, threadKey, serializedSession, ct).ConfigureAwait(false);
    }

    private static async Task SaveAsync(NpgsqlConnection conn, string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_threads (agent_name, thread_key, session_json, saved_at)
            VALUES (@a, @k, @s::jsonb, NOW())
            ON CONFLICT (agent_name, thread_key) DO UPDATE SET session_json = EXCLUDED.session_json, saved_at = NOW()
            """, conn);
        cmd.Parameters.AddWithValue("a", agentName);
        cmd.Parameters.AddWithValue("k", threadKey);
        cmd.Parameters.AddWithValue("s", serializedSession.GetRawText());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public IReadOnlyList<string> ListThreadKeys(string agentName)
    {
        using var conn = _db.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT thread_key, saved_at FROM autoorg_threads WHERE agent_name = @a ORDER BY thread_key", conn);
        cmd.Parameters.AddWithValue("a", agentName);
        var now = DateTimeOffset.UtcNow;
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var savedAt = r.GetFieldValue<DateTimeOffset>(1);
            if (_ttl is { } ttl && now - savedAt > ttl) continue;
            list.Add(r.GetString(0));
        }
        return list;
    }

    public async Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await DeleteAsync(conn, agentName, threadKey, ct).ConfigureAwait(false);
    }

    private static async Task DeleteAsync(NpgsqlConnection conn, string agentName, string threadKey, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("DELETE FROM autoorg_threads WHERE agent_name = @a AND thread_key = @k", conn);
        cmd.Parameters.AddWithValue("a", agentName);
        cmd.Parameters.AddWithValue("k", threadKey);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var handle = await PostgresTurnLock.AcquireAsync(_db, "thread", agentName, threadKey, ct).ConfigureAwait(false);
        return new LockedThread(this, handle, agentName, threadKey);
    }

    private sealed class LockedThread(PostgresAgentThreadStore store, PostgresTurnLock handle, string agent, string key) : IThreadTurn
    {
        private string Namespace(string name) => name == agent || name == $"__agent_processed__:{agent}"
            ? name : throw new InvalidOperationException("Thread namespace does not belong to this turn.");
        public Task<JsonElement?> LoadAsync(string name, CancellationToken ct)
            => store.LoadAsync(handle.Connection, Namespace(name), key, ct);
        public Task SaveAsync(string name, JsonElement session, CancellationToken ct)
            => PostgresAgentThreadStore.SaveAsync(handle.Connection, Namespace(name), key, session, ct);
        public async Task SaveWithProcessedAsync(string name, JsonElement session, JsonElement processed, CancellationToken ct)
        {
            await using var tx = await handle.Connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await SaveAsync(name, session, ct).ConfigureAwait(false);
            await SaveAsync($"__agent_processed__:{name}", processed, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        public ValueTask DisposeAsync() => handle.DisposeAsync();
    }
}

/// <summary>
/// PostgreSQL implementation of `IDistributedBudgetLedger` (`specs/tla/DistributedBudget.tla`):
/// atomic `SELECT ... FOR UPDATE` pre-call reservation + post-call reconciliation + conservative lease reaping.
/// </summary>
public sealed class PostgresDistributedBudgetLedger : IDistributedBudgetLedger
{
    private readonly PostgresConnectionSource _db;

    public PostgresDistributedBudgetLedger(string connectionString)
        : this(PostgresConnectionSource.ForConnectionString(connectionString)) { }

    public PostgresDistributedBudgetLedger(PostgresConnectionSource db)
    {
        _db = db;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_budget_ledger (
                correlation_id TEXT PRIMARY KEY,
                spent_cents BIGINT NOT NULL DEFAULT 0,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS autoorg_budget_reservations (
                reservation_id TEXT PRIMARY KEY,
                correlation_id TEXT NOT NULL REFERENCES autoorg_budget_ledger(correlation_id) ON DELETE CASCADE,
                reserved_cents BIGINT NOT NULL,
                expires_at TIMESTAMPTZ NOT NULL
            );
            """);
    }

    public async Task<BudgetReservationResult> TryReserveAsync(string correlationId, long reserveCents, long maxCents, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        if (reserveCents < 0 || maxCents < 0)
            throw new ArgumentOutOfRangeException(nameof(reserveCents), "Budget amounts must be non-negative.");
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var ins = new NpgsqlCommand("INSERT INTO autoorg_budget_ledger (correlation_id, spent_cents) VALUES (@c, 0) ON CONFLICT DO NOTHING", conn, tx))
        {
            ins.Parameters.AddWithValue("c", correlationId);
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        long spent;
        await using (var sel = new NpgsqlCommand("SELECT spent_cents FROM autoorg_budget_ledger WHERE correlation_id = @c FOR UPDATE", conn, tx))
        {
            sel.Parameters.AddWithValue("c", correlationId);
            spent = Convert.ToInt64(await sel.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }

        long totalReserved;
        await using (var sum = new NpgsqlCommand("SELECT COALESCE(SUM(reserved_cents), 0) FROM autoorg_budget_reservations WHERE correlation_id = @c", conn, tx))
        {
            sum.Parameters.AddWithValue("c", correlationId);
            totalReserved = Convert.ToInt64(await sum.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }

        if (spent + totalReserved + reserveCents > maxCents)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new BudgetReservationResult(false, null, spent, totalReserved, $"Budget ceiling {maxCents}c exceeded.");
        }

        var resId = $"res_{Guid.NewGuid():N}"[..16];
        await using (var rIns = new NpgsqlCommand("""
            INSERT INTO autoorg_budget_reservations (reservation_id, correlation_id, reserved_cents, expires_at)
            VALUES (@id, @c, @amt, NOW() + (@sec * INTERVAL '1 second'))
            """, conn, tx))
        {
            rIns.Parameters.AddWithValue("id", resId);
            rIns.Parameters.AddWithValue("c", correlationId);
            rIns.Parameters.AddWithValue("amt", reserveCents);
            rIns.Parameters.AddWithValue("sec", Math.Max(1.0, leaseDuration.TotalSeconds));
            await rIns.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new BudgetReservationResult(true, resId, spent, totalReserved + reserveCents);
    }

    public async Task ReconcileAsync(string correlationId, string reservationId, long actualCents, CancellationToken ct = default)
    {
        if (actualCents < 0)
            throw new ArgumentOutOfRangeException(nameof(actualCents), "Actual cents must be non-negative.");
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Lock parent ledger row FIRST (same lock order as TryReserveAsync: ledger -> reservations) to avoid PG 40P01 deadlocks!
        await using (var lockParent = new NpgsqlCommand("SELECT 1 FROM autoorg_budget_ledger WHERE correlation_id = @c FOR UPDATE", conn, tx))
        {
            lockParent.Parameters.AddWithValue("c", correlationId);
            await lockParent.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        long? reserved = null;
        await using (var del = new NpgsqlCommand("DELETE FROM autoorg_budget_reservations WHERE reservation_id = @id AND correlation_id = @c RETURNING reserved_cents", conn, tx))
        {
            del.Parameters.AddWithValue("id", reservationId);
            del.Parameters.AddWithValue("c", correlationId);
            var raw = await del.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (raw is not null && raw is not DBNull) reserved = Convert.ToInt64(raw);
        }

        if (reserved is { } r)
        {
            var settled = Math.Clamp(actualCents, 0, r);
            await using var upd = new NpgsqlCommand("UPDATE autoorg_budget_ledger SET spent_cents = spent_cents + @s, updated_at = NOW() WHERE correlation_id = @c", conn, tx);
            upd.Parameters.AddWithValue("s", settled);
            upd.Parameters.AddWithValue("c", correlationId);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> ReapExpiredReservationsAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Lock affected ledger rows in deterministic correlation_id order FIRST (ledger -> reservations) to prevent 40P01 deadlocks!
        var corrIds = new List<string>();
        await using (var lockParents = new NpgsqlCommand("""
            SELECT correlation_id FROM autoorg_budget_ledger
            WHERE correlation_id IN (SELECT DISTINCT correlation_id FROM autoorg_budget_reservations WHERE expires_at <= NOW())
            ORDER BY correlation_id
            FOR UPDATE
            """, conn, tx))
        await using (var pr = await lockParents.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await pr.ReadAsync(ct).ConfigureAwait(false))
                corrIds.Add(pr.GetString(0));
        }
        if (corrIds.Count == 0)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return 0;
        }

        var expired = new List<(string CorrId, long Cents)>();
        await using (var del = new NpgsqlCommand(
            "DELETE FROM autoorg_budget_reservations WHERE correlation_id = ANY(@ids) AND expires_at <= NOW() RETURNING correlation_id, reserved_cents",
            conn, tx))
        {
            del.Parameters.AddWithValue("ids", corrIds.ToArray());
            await using var r = await del.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                expired.Add((r.GetString(0), r.GetInt64(1)));
        }

        foreach (var grp in expired.GroupBy(e => e.CorrId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            await using var upd = new NpgsqlCommand("UPDATE autoorg_budget_ledger SET spent_cents = spent_cents + @s, updated_at = NOW() WHERE correlation_id = @c", conn, tx);
            upd.Parameters.AddWithValue("s", grp.Sum(x => x.Cents));
            upd.Parameters.AddWithValue("c", grp.Key);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return expired.Count;
    }

    public async Task<(long SpentCents, long ReservedCents)> GetTotalsAsync(string correlationId, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT COALESCE((SELECT spent_cents FROM autoorg_budget_ledger WHERE correlation_id = @c), 0),
                   COALESCE((SELECT SUM(reserved_cents) FROM autoorg_budget_reservations WHERE correlation_id = @c), 0)
            """, conn);
        cmd.Parameters.AddWithValue("c", correlationId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? (r.GetInt64(0), r.GetInt64(1)) : (0L, 0L);
    }
}

/// <summary>
/// Shared transaction, DB-clock lease deadline, and <c>pg_notify</c> primitives for lease-then-complete PostgreSQL
/// stores (<see cref="PostgresReminderStore"/> and <see cref="PostgresInboxStore"/>). Keeping both stores on the same
/// DB-clock lease expression ensures claims only extend a deadline and never delete rows before dispatch completes.
/// </summary>
internal static class PostgresLeaseStore
{
    public const string LeaseUntilMsSql = "NOW() + (@ms * INTERVAL '1 millisecond')";

    public static double LeaseMs(TimeSpan lease) => Math.Max(1.0, lease.TotalMilliseconds);

    public static async Task<T> TxAsync<T>(
        PostgresConnectionSource db,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body,
        CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var result = await body(conn, tx).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    public static NpgsqlCommand Cmd(
        string sql,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        params (string Name, object? Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public static NpgsqlCommand Cmd(
        string sql,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string textArg,
        string? textValue,
        params (string Name, object? Value)[] args)
    {
        var cmd = Cmd(sql, conn, tx, args);
        cmd.Parameters.Add(new NpgsqlParameter(textArg, NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)textValue ?? DBNull.Value });
        return cmd;
    }

    public static async Task NotifyAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string channel,
        string payload,
        CancellationToken ct)
    {
        await using var cmd = Cmd("SELECT pg_notify(@ch, @p)", conn, tx, ("ch", channel), ("p", payload));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// PostgreSQL durable reminder store for `.aorg` `reminder` / `cancel reminder` / `on reminder`.
/// Uses `SELECT ... FOR UPDATE SKIP LOCKED` for multi-pod lease-then-complete claim, O(1) B-tree `MIN(next_due_at)`
/// for exact-deadline sleep (0 idle QPS), and `LISTEN/NOTIFY autoorg_reminder_changed` for instant cross-pod wakeup.
/// </summary>
public sealed class PostgresReminderStore : IReminderStore, IDisposable
{
    private const string NotifyChannel = "autoorg_reminder_changed";
    private readonly PostgresConnectionSource _db;
    private readonly object _listenLock = new();
    private readonly List<Action<DateTimeOffset?>> _wakeupListeners = [];
    private CancellationTokenSource? _listenCts;
    private bool _listenStarted;

    public TimeSpan SafetyReconcileInterval => TimeSpan.FromSeconds(60);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    public PostgresReminderStore(string connectionString)
        : this(PostgresConnectionSource.ForConnectionString(connectionString)) { }

    public PostgresReminderStore(PostgresConnectionSource db)
    {
        _db = db;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_reminders (
                actor_name TEXT NOT NULL,
                actor_key TEXT NOT NULL,
                reminder_name TEXT NOT NULL,
                correlation_id TEXT NOT NULL,
                schedule_id TEXT NOT NULL DEFAULT '',
                next_due_at TIMESTAMPTZ NOT NULL,
                period_ms BIGINT NULL,
                tick_seq BIGINT NOT NULL DEFAULT 0,
                PRIMARY KEY (actor_name, actor_key, reminder_name)
            );
            CREATE INDEX IF NOT EXISTS idx_autoorg_reminders_due ON autoorg_reminders (next_due_at);
            """);
    }

    public async Task ScheduleAsync(
        string actorName,
        string key,
        string reminderName,
        string correlationId,
        TimeSpan after,
        TimeSpan? every = null,
        CancellationToken ct = default)
    {
        var schedId = Guid.NewGuid().ToString("N")[..8];
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO autoorg_reminders (actor_name, actor_key, reminder_name, correlation_id, schedule_id, next_due_at, period_ms, tick_seq)
            VALUES (@a, @k, @r, @c, @sid, NOW() + (@afterMs * INTERVAL '1 millisecond'), @periodMs, 0)
            ON CONFLICT (actor_name, actor_key, reminder_name) DO UPDATE SET
                correlation_id = EXCLUDED.correlation_id,
                schedule_id = EXCLUDED.schedule_id,
                next_due_at = EXCLUDED.next_due_at,
                period_ms = EXCLUDED.period_ms,
                tick_seq = 0
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("a", actorName);
            cmd.Parameters.AddWithValue("k", key);
            cmd.Parameters.AddWithValue("r", reminderName);
            cmd.Parameters.AddWithValue("c", correlationId);
            cmd.Parameters.AddWithValue("sid", schedId);
            cmd.Parameters.AddWithValue("afterMs", Math.Max(0.0, after.TotalMilliseconds));
            cmd.Parameters.AddWithValue("periodMs", every is { } ev && ev > TimeSpan.Zero ? (object)(long)ev.TotalMilliseconds : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await PostgresLeaseStore.NotifyAsync(conn, tx, NotifyChannel, actorName, ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "DELETE FROM autoorg_reminders WHERE actor_name = @a AND actor_key = @k AND reminder_name = @r", conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("r", reminderName);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        var sql = actorPrefix is null
            ? "SELECT MIN(next_due_at) FROM autoorg_reminders"
            : "SELECT MIN(next_due_at) FROM autoorg_reminders WHERE STARTS_WITH(actor_name, @pfx)";
        await using var cmd = new NpgsqlCommand(sql, conn);
        if (actorPrefix is not null) cmd.Parameters.AddWithValue("pfx", actorPrefix);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return raw is DateTimeOffset dto ? dto : (raw is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null);
    }

    public Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
    {
        bool shouldStart = false;
        CancellationToken listenToken = default;
        lock (_listenLock)
        {
            _wakeupListeners.Add(onEarlierDue);
            if (!_listenStarted)
            {
                _listenStarted = true;
                _listenCts = new CancellationTokenSource();
                listenToken = _listenCts.Token;
                shouldStart = true;
            }
        }
        if (ct.CanBeCanceled)
            ct.Register(() => { lock (_listenLock) _wakeupListeners.Remove(onEarlierDue); });

        if (!shouldStart)
            return Task.CompletedTask;

        void FanOut()
        {
            List<Action<DateTimeOffset?>> snap;
            lock (_listenLock) snap = _wakeupListeners.ToList();
            foreach (var cb in snap)
            {
                try { cb(null); } catch { }
            }
        }

        _ = Task.Run(async () =>
        {
            while (!listenToken.IsCancellationRequested)
            {
                try
                {
                    await using var conn = await _db.OpenConnectionAsync(listenToken).ConfigureAwait(false);
                    conn.Notification += (_, _) => FanOut();
                    await using (var listen = new NpgsqlCommand($"LISTEN {NotifyChannel}", conn))
                        await listen.ExecuteNonQueryAsync(listenToken).ConfigureAwait(false);
                    // Trigger one wakeup right after (re)subscribing so any notify missed during reconnect is caught
                    FanOut();
                    while (!listenToken.IsCancellationRequested)
                        await conn.WaitAsync(listenToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), listenToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, listenToken);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_listenLock)
        {
            _wakeupListeners.Clear();
            try { _listenCts?.Cancel(); } catch { }
            _listenCts?.Dispose();
            _listenCts = null;
        }
    }

    public Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
        => PostgresLeaseStore.TxAsync<IReadOnlyList<DueReminderTick>>(_db, async (conn, tx) =>
        {
            var claimed = new List<(string Actor, string Key, string Name, string Corr, string SchedId, long? PeriodMs, long NextSeq)>();
            var sql = actorPrefix is null
                ? """
                  SELECT actor_name, actor_key, reminder_name, correlation_id, schedule_id, period_ms, tick_seq
                  FROM autoorg_reminders
                  WHERE next_due_at <= NOW()
                  ORDER BY next_due_at
                  LIMIT 64
                  FOR UPDATE SKIP LOCKED
                  """
                : """
                  SELECT actor_name, actor_key, reminder_name, correlation_id, schedule_id, period_ms, tick_seq
                  FROM autoorg_reminders
                  WHERE next_due_at <= NOW() AND STARTS_WITH(actor_name, @pfx)
                  ORDER BY next_due_at
                  LIMIT 64
                  FOR UPDATE SKIP LOCKED
                  """;
            await using (var sel = actorPrefix is null
                ? PostgresLeaseStore.Cmd(sql, conn, tx)
                : PostgresLeaseStore.Cmd(sql, conn, tx, ("pfx", actorPrefix)))
            {
                await using var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    claimed.Add((
                        r.GetString(0),
                        r.GetString(1),
                        r.GetString(2),
                        r.GetString(3),
                        r.GetString(4),
                        r.IsDBNull(5) ? null : r.GetInt64(5),
                        r.GetInt64(6) + 1));
                }
            }

            var claimedAt = DateTimeOffset.UtcNow;
            var leaseMs = PostgresLeaseStore.LeaseMs(LeaseDuration);
            foreach (var item in claimed)
            {
                await using var upd = PostgresLeaseStore.Cmd(
                    $"UPDATE autoorg_reminders SET next_due_at = {PostgresLeaseStore.LeaseUntilMsSql} WHERE actor_name = @a AND actor_key = @k AND reminder_name = @r",
                    conn, tx,
                    ("ms", leaseMs),
                    ("a", item.Actor),
                    ("k", item.Key),
                    ("r", item.Name));
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return claimed.Select(c => new DueReminderTick(
                c.Actor, c.Key, c.Name, c.Corr, c.NextSeq, c.SchedId, claimedAt,
                c.PeriodMs is { } pms and > 0 ? TimeSpan.FromMilliseconds(pms) : null)).ToList();
        }, ct);

    public async Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
    {
        const string where = "WHERE actor_name = @a AND actor_key = @k AND reminder_name = @r AND schedule_id = @sid AND tick_seq = @prevSeq";
        if (tick.Period is { } period && period > TimeSpan.Zero)
        {
            await PostgresLeaseStore.TxAsync(_db, async (conn, tx) =>
            {
                await using var upd = PostgresLeaseStore.Cmd(
                    $"UPDATE autoorg_reminders SET tick_seq = @seq, next_due_at = {PostgresLeaseStore.LeaseUntilMsSql} {where}",
                    conn, tx,
                    ("seq", tick.TickSeq),
                    ("ms", PostgresLeaseStore.LeaseMs(period)),
                    ("a", tick.ActorName),
                    ("k", tick.Key),
                    ("r", tick.ReminderName),
                    ("sid", tick.ScheduleId),
                    ("prevSeq", tick.TickSeq - 1));
                var updated = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (updated > 0)
                    await PostgresLeaseStore.NotifyAsync(conn, tx, NotifyChannel, tick.ActorName, ct).ConfigureAwait(false);
                return updated;
            }, ct).ConfigureAwait(false);
        }
        else
        {
            await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var del = PostgresLeaseStore.Cmd(
                $"DELETE FROM autoorg_reminders {where}",
                conn, null,
                ("a", tick.ActorName),
                ("k", tick.Key),
                ("r", tick.ReminderName),
                ("sid", tick.ScheduleId),
                ("prevSeq", tick.TickSeq - 1));
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var list = new List<ScheduledReminderInfo>();
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        var sql = actorPrefix is null
            ? "SELECT actor_name, actor_key, reminder_name, correlation_id, next_due_at, period_ms, tick_seq FROM autoorg_reminders ORDER BY next_due_at"
            : "SELECT actor_name, actor_key, reminder_name, correlation_id, next_due_at, period_ms, tick_seq FROM autoorg_reminders WHERE STARTS_WITH(actor_name, @pfx) ORDER BY next_due_at";
        await using var cmd = new NpgsqlCommand(sql, conn);
        if (actorPrefix is not null) cmd.Parameters.AddWithValue("pfx", actorPrefix);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ScheduledReminderInfo(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetFieldValue<DateTimeOffset>(4),
                r.IsDBNull(5) ? null : TimeSpan.FromMilliseconds(r.GetInt64(5)),
                r.GetInt64(6)));
        }
        return list;
    }
}

/// <summary>
/// PostgreSQL durable inbox (`[actors] backend = "postgres"`), shared by every replica and both runtimes. Schema
/// (`docs/persistence.md`, "Inbox store"): <c>autoorg_inbox_entries</c> holds each canonical <c>autoorg.ingress.v1</c>
/// document plus query columns, <c>autoorg_inbox_lanes</c> holds head/tail sequence numbers, the epoch-fenced lease, and
/// <c>ready_at</c> so claiming is an index scan over ready lanes (<c>FOR UPDATE SKIP LOCKED</c>), and
/// <c>autoorg_inbox_outputs</c> is the correlation-scoped output log, numbered per scope by <c>autoorg_inbox_feeds</c>. Admission locks the lane row, so lane depth is
/// exact; scope depth is a count cached for one second plus local admits (soft). <c>LISTEN/NOTIFY autoorg_inbox_ready</c>
/// wakes dispatchers on every pod.
/// </summary>
public sealed class PostgresInboxStore : IFencedInboxStore, IDisposable
{
    private const string NotifyChannel = "autoorg_inbox_ready";
    private static readonly string[] OpenStatuses = [InboxStatus.Queued, InboxStatus.Leased];
    private static readonly string[] TerminalStatuses = [InboxStatus.Completed, InboxStatus.Failed, InboxStatus.Dead, InboxStatus.Cancelled];

    private readonly PostgresConnectionSource _db;
    private readonly object _listenLock = new();
    private readonly List<Action<string>> _listeners = [];
    private readonly Dictionary<string, (long Count, DateTimeOffset At)> _scopeDepth = new(StringComparer.Ordinal);
    private CancellationTokenSource? _listenCts;

    private readonly bool _ordered;
    public string Capabilities => "durable;multi-writer;push-wakeup;fifo:strict" + (_ordered ? $";{IInboxStore.OrderedOutputs}" : "");
    public TimeSpan SafetyReconcileInterval => TimeSpan.FromSeconds(1);

    public PostgresInboxStore(string connectionString) : this(connectionString, orderedOutputs: false) { }
    public PostgresInboxStore(PostgresConnectionSource db) : this(db, orderedOutputs: false) { }

    public PostgresInboxStore(string connectionString, bool orderedOutputs)
        : this(PostgresConnectionSource.ForConnectionString(connectionString), orderedOutputs) { }

    /// <summary>
    /// With <paramref name="orderedOutputs"/> it keeps the feed for <see cref="ListOutputsAfterAsync"/>. The appends of one
    /// scope then wait for each other's commits, so leave it off unless something reads the feed, and on for every host of a database.
    /// </summary>
    public PostgresInboxStore(PostgresConnectionSource db, bool orderedOutputs)
    {
        _db = db;
        _ordered = orderedOutputs;
        PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_inbox_entries (
                scope TEXT NOT NULL,
                envelope_id TEXT NOT NULL,
                lane_key TEXT NOT NULL,
                lane_seq BIGINT NOT NULL,
                target TEXT NOT NULL,
                correlation_id TEXT NOT NULL,
                receipt_sha256 TEXT NOT NULL,
                body_sha256 TEXT NOT NULL,
                status TEXT NOT NULL,
                attempts INT NOT NULL DEFAULT 0,
                next_attempt_at TIMESTAMPTZ NULL,
                entry_json JSONB NOT NULL,
                admitted_at TIMESTAMPTZ NOT NULL,
                handed_off_at TIMESTAMPTZ NULL,
                completed_at TIMESTAMPTZ NULL,
                expires_at TIMESTAMPTZ NULL,
                PRIMARY KEY (scope, envelope_id),
                UNIQUE (scope, lane_key, lane_seq),
                UNIQUE (scope, receipt_sha256)
            );
            CREATE INDEX IF NOT EXISTS autoorg_inbox_entries_status ON autoorg_inbox_entries (scope, status, admitted_at);
            CREATE INDEX IF NOT EXISTS autoorg_inbox_entries_expires ON autoorg_inbox_entries (expires_at) WHERE expires_at IS NOT NULL;
            CREATE TABLE IF NOT EXISTS autoorg_inbox_lanes (
                scope TEXT NOT NULL,
                lane_key TEXT NOT NULL,
                head_seq BIGINT NOT NULL DEFAULT 1,
                tail_seq BIGINT NOT NULL DEFAULT 0,
                ready_at TIMESTAMPTZ NULL,
                blocked BOOLEAN NOT NULL DEFAULT FALSE,
                claimed_by TEXT NULL,
                claimed_until TIMESTAMPTZ NULL,
                epoch BIGINT NOT NULL DEFAULT 0,
                PRIMARY KEY (scope, lane_key)
            );
            CREATE INDEX IF NOT EXISTS autoorg_inbox_lanes_ready ON autoorg_inbox_lanes (scope, ready_at) WHERE ready_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS autoorg_inbox_lanes_depth ON autoorg_inbox_lanes (scope, (tail_seq - head_seq + 1) DESC, lane_key);
            CREATE TABLE IF NOT EXISTS autoorg_inbox_outputs (
                scope TEXT NOT NULL,
                envelope_id TEXT NOT NULL,
                correlation_id TEXT NOT NULL,
                output_json JSONB NOT NULL,
                emitted_at TIMESTAMPTZ NOT NULL,
                root_envelope_id TEXT NULL,
                PRIMARY KEY (scope, envelope_id)
            );
            CREATE INDEX IF NOT EXISTS autoorg_inbox_outputs_corr ON autoorg_inbox_outputs (scope, correlation_id, emitted_at);
            CREATE INDEX IF NOT EXISTS autoorg_inbox_outputs_root ON autoorg_inbox_outputs (scope, root_envelope_id) WHERE root_envelope_id IS NOT NULL;
            CREATE TABLE IF NOT EXISTS autoorg_inbox_scopes (
                scope TEXT PRIMARY KEY,
                secret BYTEA NOT NULL,
                retired BOOLEAN NOT NULL DEFAULT FALSE
            );
            """);
        if (_ordered) PostgresPersistence.ExecuteSchemaDdl(_db, """
            CREATE TABLE IF NOT EXISTS autoorg_inbox_feeds (
                scope TEXT PRIMARY KEY,
                last_seq BIGINT NOT NULL,
                purged JSONB NOT NULL DEFAULT '{}'
            );
            DO $$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_attribute
                    WHERE attrelid = 'autoorg_inbox_outputs'::regclass AND attname = 'seq' AND NOT attisdropped) THEN
                    ALTER TABLE autoorg_inbox_outputs ADD COLUMN IF NOT EXISTS msg_type TEXT NULL, ADD COLUMN IF NOT EXISTS size INT NULL,
                        ADD COLUMN IF NOT EXISTS seq BIGINT NULL;
                END IF;
            END $$;
            CREATE UNIQUE INDEX IF NOT EXISTS autoorg_inbox_outputs_seq ON autoorg_inbox_outputs (scope, seq) WHERE seq IS NOT NULL;
            CREATE INDEX IF NOT EXISTS autoorg_inbox_outputs_age ON autoorg_inbox_outputs (emitted_at, scope, envelope_id);
            """);
    }

    private sealed record LaneRow(long Head, long Tail, bool Blocked, string? ClaimedBy, long Epoch, bool ClaimLive);

    private Task<T> TxAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct)
        => PostgresLeaseStore.TxAsync(_db, body, ct);

    private static NpgsqlCommand Cmd(string sql, NpgsqlConnection conn, NpgsqlTransaction? tx, params (string Name, object? Value)[] args)
        => PostgresLeaseStore.Cmd(sql, conn, tx, args);

    private static NpgsqlCommand Cmd(string sql, NpgsqlConnection conn, NpgsqlTransaction? tx, string textArg, string? textValue,
        params (string Name, object? Value)[] args)
        => PostgresLeaseStore.Cmd(sql, conn, tx, textArg, textValue, args);

    private static object Ts(DateTimeOffset? t) => t is { } v ? v.ToUniversalTime() : DBNull.Value;

    private static async Task<InboxEntry?> LoadEntryAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string scope, string envelopeId, bool forUpdate, CancellationToken ct)
    {
        await using var cmd = Cmd($"SELECT entry_json::text FROM autoorg_inbox_entries WHERE scope=@s AND envelope_id=@e{(forUpdate ? " FOR UPDATE" : "")}",
            conn, tx, ("s", scope), ("e", envelopeId));
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string json ? InboxEntryCodec.Parse(json) : null;
    }

    private static async Task InsertEntryAsync(NpgsqlConnection conn, NpgsqlTransaction tx, InboxEntry e, CancellationToken ct)
    {
        await using var cmd = Cmd("""
            INSERT INTO autoorg_inbox_entries (scope, envelope_id, lane_key, lane_seq, target, correlation_id, receipt_sha256, body_sha256,
                status, attempts, next_attempt_at, entry_json, admitted_at, handed_off_at, completed_at, expires_at)
            VALUES (@s, @e, @lk, @seq, @t, @c, @r, @b, @st, @a, @n, @j::jsonb, @adm, @h, @done, @exp)
            """, conn, tx,
            ("s", e.Scope), ("e", e.EnvelopeId), ("lk", e.LaneKey), ("seq", e.LaneSeq), ("t", e.Envelope.Target), ("c", e.Envelope.CorrelationId),
            ("r", e.ReceiptIdSha256), ("b", e.Admission.BodySha256), ("st", e.Status), ("a", e.Attempts), ("n", Ts(e.NextAttemptAtUtc)),
            ("j", InboxEntryCodec.Serialize(e)), ("adm", Ts(e.Admission.AdmittedAtUtc)), ("h", Ts(e.HandedOffAtUtc)),
            ("done", Ts(e.CompletedAtUtc)), ("exp", Ts(e.ExpiresAtUtc)));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteEntryAsync(NpgsqlConnection conn, NpgsqlTransaction tx, InboxEntry e, CancellationToken ct)
    {
        await using var cmd = Cmd("""
            UPDATE autoorg_inbox_entries SET lane_seq=@seq, status=@st, attempts=@a, next_attempt_at=@n, entry_json=@j::jsonb,
                handed_off_at=@h, completed_at=@done, expires_at=@exp
            WHERE scope=@s AND envelope_id=@e
            """, conn, tx,
            ("s", e.Scope), ("e", e.EnvelopeId), ("seq", e.LaneSeq), ("st", e.Status), ("a", e.Attempts), ("n", Ts(e.NextAttemptAtUtc)),
            ("j", InboxEntryCodec.Serialize(e)), ("h", Ts(e.HandedOffAtUtc)), ("done", Ts(e.CompletedAtUtc)), ("exp", Ts(e.ExpiresAtUtc)));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<LaneRow?> LoadLaneAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope, string laneKey, CancellationToken ct)
    {
        await using var cmd = Cmd("""
            SELECT head_seq, tail_seq, blocked, claimed_by, epoch, (claimed_until IS NOT NULL AND claimed_until > NOW())
            FROM autoorg_inbox_lanes WHERE scope=@s AND lane_key=@l FOR UPDATE
            """, conn, tx, ("s", scope), ("l", laneKey));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
        return new LaneRow(r.GetInt64(0), r.GetInt64(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4), r.GetBoolean(5));
    }

    /// <summary>Moves the head to the next queued entry after <paramref name="fromSeq"/> (or past the tail) and frees the lease; deletes the lane once it is empty.</summary>
    private static async Task AdvanceAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope, string laneKey, long fromSeq, CancellationToken ct)
    {
        await using var cmd = Cmd("""
            WITH nxt AS (
                SELECT lane_seq, next_attempt_at FROM autoorg_inbox_entries
                WHERE scope=@s AND lane_key=@l AND lane_seq > @from AND status='queued'
                ORDER BY lane_seq LIMIT 1)
            UPDATE autoorg_inbox_lanes SET
                head_seq = COALESCE((SELECT lane_seq FROM nxt), tail_seq + 1),
                ready_at = CASE WHEN EXISTS (SELECT 1 FROM nxt) THEN COALESCE((SELECT next_attempt_at FROM nxt), NOW()) ELSE NULL END,
                blocked = FALSE, claimed_by = NULL, claimed_until = NULL
            WHERE scope=@s AND lane_key=@l;
            DELETE FROM autoorg_inbox_lanes
            WHERE scope=@s AND lane_key=@l AND head_seq > tail_seq AND NOT blocked AND claimed_by IS NULL;
            """, conn, tx, ("s", scope), ("l", laneKey), ("from", fromSeq));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Locks the lane row, creating it when it does not exist. A recreated lane continues after the highest sequence
    /// number its retained entries still use, so <c>UNIQUE (scope, lane_key, lane_seq)</c> and lane order hold. A lane
    /// deleted by a concurrent transaction between the insert and the lock is simply created again.
    /// </summary>
    private static async Task<LaneRow> EnsureLaneAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope, string laneKey, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using (var ensure = Cmd("""
                INSERT INTO autoorg_inbox_lanes (scope, lane_key, head_seq, tail_seq)
                SELECT @s, @l, m + 1, m FROM (
                    SELECT COALESCE(MAX(lane_seq), 0) AS m FROM autoorg_inbox_entries WHERE scope=@s AND lane_key=@l) retained
                ON CONFLICT (scope, lane_key) DO NOTHING
                """, conn, tx, ("s", scope), ("l", laneKey)))
                await ensure.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (await LoadLaneAsync(conn, tx, scope, laneKey, ct).ConfigureAwait(false) is { } lane) return lane;
            if (attempt >= 20) throw new InvalidOperationException($"Could not lock inbox lane '{laneKey}' in scope '{scope}'.");
        }
    }

    private static Task NotifyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope, CancellationToken ct)
        => PostgresLeaseStore.NotifyAsync(conn, tx, NotifyChannel, scope, ct);

    private async Task<long> ScopeDepthAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope, CancellationToken ct, bool exact = false)
    {
        if (exact)
        {
            await using var lockCmd = Cmd("SELECT pg_advisory_xact_lock(hashtext('autoorg:inbox_quota:' || @s))", conn, tx, ("s", scope));
            await lockCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            lock (_scopeDepth)
                if (_scopeDepth.TryGetValue(scope, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromSeconds(1))
                    return cached.Count;
        }
        await using var cmd = Cmd("SELECT COUNT(*) FROM autoorg_inbox_entries WHERE scope=@s AND status = ANY(@open)", conn, tx, ("s", scope), ("open", OpenStatuses));
        var count = (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        lock (_scopeDepth) _scopeDepth[scope] = (count, DateTimeOffset.UtcNow);
        return count;
    }

    private void CountLocalAdmit(string scope)
    {
        lock (_scopeDepth)
            if (_scopeDepth.TryGetValue(scope, out var cached))
                _scopeDepth[scope] = (cached.Count + 1, cached.At);
    }

    private static async Task<bool> LockActiveScopeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope, CancellationToken ct)
    {
        // Concurrent writers share the lock until commit. Retirement updates the row before purging.
        await using var active = Cmd("SELECT NOT retired FROM autoorg_inbox_scopes WHERE scope=@s FOR SHARE",
            conn, tx, ("s", scope));
        return await active.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    public Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
        => AdmitAsync(entry, limits, requireActiveScope: false, ct);

    public Task<InboxAdmitResult> TryAdmitToActiveScopeAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
        => AdmitAsync(entry, limits, requireActiveScope: true, ct);

    private async Task<InboxAdmitResult> AdmitAsync(InboxEntry entry, InboxLimits limits, bool requireActiveScope, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (requireActiveScope && !await LockActiveScopeAsync(conn, tx, entry.Scope, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Inbox scope is missing or retired.");
            var lane = await EnsureLaneAsync(conn, tx, entry.Scope, entry.LaneKey, ct).ConfigureAwait(false);
            var laneDepth = lane.Tail >= lane.Head ? lane.Tail - lane.Head + 1 : 0;
            var scopeDepth = await ScopeDepthAsync(conn, tx, entry.Scope, ct, limits.ExactDepth).ConfigureAwait(false);

            var existing = await LoadEntryAsync(conn, tx, entry.Scope, entry.EnvelopeId, forUpdate: false, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                var decision = existing.Admission.BodySha256 == entry.Admission.BodySha256 ? InboxAdmitDecision.Duplicate : InboxAdmitDecision.Conflict;
                return new InboxAdmitResult(decision, existing,
                    await LanePositionAsync(entry.Scope, entry.EnvelopeId, ct).ConfigureAwait(false) ?? -1, laneDepth, scopeDepth);
            }
            if (laneDepth >= limits.MaxLaneDepth)
                return new InboxAdmitResult(InboxAdmitDecision.LaneFull, null, -1, laneDepth, scopeDepth);
            if (scopeDepth >= limits.MaxDepth)
                return new InboxAdmitResult(InboxAdmitDecision.ScopeFull, null, -1, laneDepth, scopeDepth);

            var seq = lane.Tail + 1;
            var head = lane.Head > lane.Tail ? seq : lane.Head;
            var stored = entry with { LaneSeq = seq, Status = InboxStatus.Queued, Attempts = 0 };
            try
            {
                await InsertEntryAsync(conn, tx, stored, ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && attempt == 0)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                continue;
            }
            await using (var upd = Cmd("""
                UPDATE autoorg_inbox_lanes SET tail_seq=@seq, head_seq=@head,
                    ready_at = CASE WHEN @head = @seq AND NOT blocked THEN NOW() ELSE ready_at END
                WHERE scope=@s AND lane_key=@l
                """, conn, tx, ("s", entry.Scope), ("l", entry.LaneKey), ("seq", seq), ("head", head)))
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await NotifyAsync(conn, tx, entry.Scope, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            CountLocalAdmit(entry.Scope);
            return new InboxAdmitResult(InboxAdmitDecision.Admitted, stored, seq - head, seq - head + 1, scopeDepth + 1);
        }
    }

    private async Task<IReadOnlyList<InboxClaim>> ClaimAsync(string scope, string? laneKey, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets, CancellationToken ct)
    {
        if (max <= 0) return [];
        return await TxAsync(async (conn, tx) =>
        {
            var picked = new List<(string Lane, long Head, string EnvelopeId)>();
            await using (var pick = Cmd($"""
                SELECT l.lane_key, l.head_seq, e.envelope_id FROM autoorg_inbox_lanes l
                JOIN autoorg_inbox_entries e ON e.scope = l.scope AND e.lane_key = l.lane_key AND e.lane_seq = l.head_seq
                WHERE l.scope=@s AND (@lk IS NULL OR l.lane_key=@lk)
                  AND NOT l.blocked AND l.ready_at <= NOW() AND (l.claimed_until IS NULL OR l.claimed_until < NOW())
                  AND e.status = ANY(@open) AND (e.next_attempt_at IS NULL OR e.next_attempt_at <= NOW())
                  AND NOT (e.target = ANY(@excluded))
                ORDER BY l.ready_at LIMIT @n
                FOR UPDATE OF l SKIP LOCKED
                """, conn, tx, "lk", laneKey, ("s", scope), ("open", OpenStatuses),
                ("excluded", (excludedTargets ?? []).ToArray()), ("n", max)))
            await using (var r = await pick.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false)) picked.Add((r.GetString(0), r.GetInt64(1), r.GetString(2)));

            var result = new List<InboxClaim>(picked.Count);
            foreach (var (lane, head, envelopeId) in picked)
            {
                long epoch;
                await using (var upd = Cmd($"""
                    UPDATE autoorg_inbox_lanes SET claimed_by=@o, claimed_until = {PostgresLeaseStore.LeaseUntilMsSql}, epoch = epoch + 1
                    WHERE scope=@s AND lane_key=@l RETURNING epoch
                    """, conn, tx, ("s", scope), ("l", lane), ("o", owner), ("ms", PostgresLeaseStore.LeaseMs(lease))))
                    epoch = (long)(await upd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
                var entry = (await LoadEntryAsync(conn, tx, scope, envelopeId, forUpdate: true, ct).ConfigureAwait(false))!;
                var leased = entry with { Status = InboxStatus.Leased, Attempts = entry.Attempts + 1, NextAttemptAtUtc = null };
                await WriteEntryAsync(conn, tx, leased, ct).ConfigureAwait(false);
                result.Add(new InboxClaim(scope, lane, head, owner, epoch, leased));
            }
            return (IReadOnlyList<InboxClaim>)result;
        }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
        => ClaimAsync(scope, null, owner, max, lease, excludedTargets, ct);

    public async Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
        => (await ClaimAsync(scope, laneKey, owner, 1, lease, null, ct).ConfigureAwait(false)).FirstOrDefault();

    public async Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = Cmd($"""
            UPDATE autoorg_inbox_lanes SET claimed_until = {PostgresLeaseStore.LeaseUntilMsSql}
            WHERE scope=@s AND lane_key=@l AND claimed_by=@o AND epoch=@ep AND head_seq=@seq
            """, conn, null, ("s", claim.Scope), ("l", claim.LaneKey), ("o", claim.Owner), ("ep", claim.Epoch), ("seq", claim.Seq),
            ("ms", PostgresLeaseStore.LeaseMs(lease)));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>Locks the lane and its head; returns the head only while <paramref name="claim"/> still holds them.</summary>
    private static async Task<InboxEntry?> FencedHeadAsync(NpgsqlConnection conn, NpgsqlTransaction tx, InboxClaim claim, CancellationToken ct)
    {
        var lane = await LoadLaneAsync(conn, tx, claim.Scope, claim.LaneKey, ct).ConfigureAwait(false);
        if (lane is null || lane.ClaimedBy != claim.Owner || lane.Epoch != claim.Epoch || lane.Head != claim.Seq) return null;
        var head = await LoadEntryAsync(conn, tx, claim.Scope, claim.Entry.EnvelopeId, forUpdate: true, ct).ConfigureAwait(false);
        return head is not null && head.LaneSeq == claim.Seq && head.Status == InboxStatus.Leased ? head : null;
    }

    public Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            if (await FencedHeadAsync(conn, tx, claim, ct).ConfigureAwait(false) is not { } head) return false;
            var now = InboxEntryCodec.Truncate(DateTimeOffset.UtcNow);
            switch (transition)
            {
                case InboxTransition.HandOff h:
                    await WriteEntryAsync(conn, tx, head with { Status = InboxStatus.HandedOff, Outcome = h.Outcome, ExecutedPod = h.ExecutedPod, HandedOffAtUtc = now, LastError = null }, ct).ConfigureAwait(false);
                    await AdvanceAsync(conn, tx, claim.Scope, claim.LaneKey, claim.Seq, ct).ConfigureAwait(false);
                    break;
                case InboxTransition.Complete c:
                    await WriteEntryAsync(conn, tx, head with { Status = InboxStatus.Completed, Outcome = c.Outcome, ExecutedPod = c.ExecutedPod,
                        HandedOffAtUtc = now, CompletedAtUtc = now, ExpiresAtUtc = now + c.Retention, LastError = null }, ct).ConfigureAwait(false);
                    await AdvanceAsync(conn, tx, claim.Scope, claim.LaneKey, claim.Seq, ct).ConfigureAwait(false);
                    break;
                case InboxTransition.Fail f:
                    await WriteEntryAsync(conn, tx, head with { Status = InboxStatus.Failed, Outcome = f.Outcome, OutputsComplete = f.OutputsComplete, LastError = f.Error,
                        CompletedAtUtc = now, ExpiresAtUtc = now + f.Retention }, ct).ConfigureAwait(false);
                    await AdvanceAsync(conn, tx, claim.Scope, claim.LaneKey, claim.Seq, ct).ConfigureAwait(false);
                    break;
                case InboxTransition.Retry r:
                    var next = InboxEntryCodec.Truncate(r.NextAttemptAtUtc);
                    await WriteEntryAsync(conn, tx, head with { Status = InboxStatus.Queued, NextAttemptAtUtc = next, LastError = r.Error }, ct).ConfigureAwait(false);
                    await using (var upd = Cmd("UPDATE autoorg_inbox_lanes SET claimed_by=NULL, claimed_until=NULL, ready_at=@r WHERE scope=@s AND lane_key=@l",
                        conn, tx, ("s", claim.Scope), ("l", claim.LaneKey), ("r", Ts(next))))
                        await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    break;
                case InboxTransition.Dead d:
                    await WriteEntryAsync(conn, tx, head with { Status = InboxStatus.Dead, Outcome = InboxOutcome.InternalError, LastError = d.Error,
                        CompletedAtUtc = now, ExpiresAtUtc = now + d.Retention }, ct).ConfigureAwait(false);
                    if (d.BlockLane)
                    {
                        await using var upd = Cmd("UPDATE autoorg_inbox_lanes SET blocked=TRUE, ready_at=NULL, claimed_by=NULL, claimed_until=NULL WHERE scope=@s AND lane_key=@l",
                            conn, tx, ("s", claim.Scope), ("l", claim.LaneKey));
                        await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    else await AdvanceAsync(conn, tx, claim.Scope, claim.LaneKey, claim.Seq, ct).ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(transition));
            }
            await NotifyAsync(conn, tx, claim.Scope, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            if (await FencedHeadAsync(conn, tx, claim, ct).ConfigureAwait(false) is not { } head) return false;
            await WriteEntryAsync(conn, tx, head with { Status = InboxStatus.Queued }, ct).ConfigureAwait(false);
            await using (var upd = Cmd("UPDATE autoorg_inbox_lanes SET claimed_by=NULL, claimed_until=NULL, ready_at=NOW() WHERE scope=@s AND lane_key=@l",
                conn, tx, ("s", claim.Scope), ("l", claim.LaneKey)))
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await NotifyAsync(conn, tx, claim.Scope, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            var e = await LoadEntryAsync(conn, tx, scope, envelopeId, forUpdate: true, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.HandedOff) return false;
            var now = InboxEntryCodec.Truncate(DateTimeOffset.UtcNow);
            await WriteEntryAsync(conn, tx, e with { Status = InboxStatus.Completed, OutputsComplete = outputsComplete, NextAttemptAtUtc = null, CompletedAtUtc = now, ExpiresAtUtc = now + retention }, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            var e = await LoadEntryAsync(conn, tx, scope, envelopeId, forUpdate: true, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.HandedOff) return false;
            await WriteEntryAsync(conn, tx, e with { NextAttemptAtUtc = InboxEntryCodec.Truncate(DateTimeOffset.UtcNow + lease) }, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public async Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await LoadEntryAsync(conn, null, scope, envelopeId, forUpdate: false, ct).ConfigureAwait(false);
    }

    public async Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = Cmd("SELECT entry_json::text FROM autoorg_inbox_entries WHERE scope=@s AND receipt_sha256=@r", conn, null, ("s", scope), ("r", receiptIdSha256));
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string json ? InboxEntryCodec.Parse(json) : null;
    }

    public async Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = Cmd("""
            SELECT e.lane_seq - l.head_seq FROM autoorg_inbox_entries e
            JOIN autoorg_inbox_lanes l ON l.scope = e.scope AND l.lane_key = e.lane_key
            WHERE e.scope=@s AND e.envelope_id=@e AND e.status = ANY(@open)
            """, conn, null, ("s", scope), ("e", envelopeId), ("open", OpenStatuses));
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is long position ? position : null;
    }

    public async Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        long depth, handedOff, dead;
        double oldest;
        await using (var cmd = Cmd("""
            SELECT COUNT(*) FILTER (WHERE status = ANY(@open)),
                   COALESCE(EXTRACT(EPOCH FROM (NOW() - MIN(admitted_at) FILTER (WHERE status = ANY(@open)))), 0)::float8,
                   COUNT(*) FILTER (WHERE status = 'handed_off'),
                   COUNT(*) FILTER (WHERE status = 'dead')
            FROM autoorg_inbox_entries WHERE scope=@s
            """, conn, null, ("s", scope), ("open", OpenStatuses)))
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await r.ReadAsync(ct).ConfigureAwait(false);
            depth = r.GetInt64(0);
            oldest = Math.Max(0, r.GetDouble(1));
            handedOff = r.GetInt64(2);
            dead = r.GetInt64(3);
        }
        var top = new List<InboxLaneDepth>();
        await using (var cmd = Cmd("""
            SELECT lane_key, tail_seq - head_seq + 1 FROM autoorg_inbox_lanes
            WHERE scope=@s AND tail_seq - head_seq + 1 > 0 ORDER BY tail_seq - head_seq + 1 DESC, lane_key LIMIT @n
            """, conn, null, ("s", scope), ("n", topLanes)))
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await r.ReadAsync(ct).ConfigureAwait(false)) top.Add(new InboxLaneDepth(r.GetString(0), r.GetInt64(1)));
        long lanes;
        await using (var cmd = Cmd("SELECT COUNT(*) FROM autoorg_inbox_lanes WHERE scope=@s", conn, null, ("s", scope)))
            lanes = (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        return new InboxStats(depth, oldest, handedOff, dead, top, lanes);
    }

    public async Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = Cmd("""
            SELECT entry_json::text FROM autoorg_inbox_entries
            WHERE scope=@s AND (@st IS NULL OR status=@st) AND (@c IS NULL OR envelope_id COLLATE "C" > @c COLLATE "C")
            ORDER BY envelope_id COLLATE "C" LIMIT @n
            """, conn, null, ("s", scope), ("n", limit + 1));
        cmd.Parameters.Add(new NpgsqlParameter("st", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)status ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)cursor ?? DBNull.Value });
        var entries = new List<InboxEntry>();
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await r.ReadAsync(ct).ConfigureAwait(false)) entries.Add(InboxEntryCodec.Parse(r.GetString(0)));
        var next = entries.Count > limit ? entries[limit - 1].EnvelopeId : null;
        return new InboxPage(entries.Take(limit).ToList(), next);
    }

    public Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            var e = await LoadEntryAsync(conn, tx, scope, envelopeId, forUpdate: true, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.Dead) return false;
            var lane = await EnsureLaneAsync(conn, tx, scope, e.LaneKey, ct).ConfigureAwait(false);
            var reset = e with { Status = InboxStatus.Queued, Attempts = 0, NextAttemptAtUtc = null, Outcome = null, CompletedAtUtc = null, ExpiresAtUtc = null };
            if (lane.Blocked && lane.Head == e.LaneSeq)
            {
                await WriteEntryAsync(conn, tx, reset, ct).ConfigureAwait(false);
                await using var upd = Cmd("UPDATE autoorg_inbox_lanes SET blocked=FALSE, ready_at=NOW() WHERE scope=@s AND lane_key=@l",
                    conn, tx, ("s", scope), ("l", e.LaneKey));
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            else
            {
                var seq = lane.Tail + 1;
                await WriteEntryAsync(conn, tx, reset with { LaneSeq = seq }, ct).ConfigureAwait(false);
                await using var upd = Cmd("""
                    UPDATE autoorg_inbox_lanes SET
                        ready_at = CASE WHEN head_seq > tail_seq AND NOT blocked THEN NOW() ELSE ready_at END,
                        head_seq = CASE WHEN head_seq > tail_seq THEN @seq ELSE head_seq END,
                        tail_seq = @seq
                    WHERE scope=@s AND lane_key=@l
                    """, conn, tx, ("s", scope), ("l", e.LaneKey), ("seq", seq));
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await NotifyAsync(conn, tx, scope, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            var e = await LoadEntryAsync(conn, tx, scope, envelopeId, forUpdate: true, ct).ConfigureAwait(false);
            if (e is null || e.Status != InboxStatus.Queued) return false;
            var lane = (await LoadLaneAsync(conn, tx, scope, e.LaneKey, ct).ConfigureAwait(false))!;
            if (lane.Head == e.LaneSeq && lane.ClaimLive) return false;
            var now = InboxEntryCodec.Truncate(DateTimeOffset.UtcNow);
            await WriteEntryAsync(conn, tx, e with { Status = InboxStatus.Cancelled, CompletedAtUtc = now, ExpiresAtUtc = now + retention }, ct).ConfigureAwait(false);
            if (lane.Head == e.LaneSeq) await AdvanceAsync(conn, tx, scope, e.LaneKey, e.LaneSeq, ct).ConfigureAwait(false);
            await NotifyAsync(conn, tx, scope, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            var e = await LoadEntryAsync(conn, tx, scope, envelopeId, forUpdate: true, ct).ConfigureAwait(false);
            if (e is null || !InboxStatus.IsTerminal(e.Status)) return false;
            var lane = await LoadLaneAsync(conn, tx, scope, e.LaneKey, ct).ConfigureAwait(false);
            await using (var del = Cmd("DELETE FROM autoorg_inbox_entries WHERE scope=@s AND envelope_id=@e", conn, tx, ("s", scope), ("e", envelopeId)))
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (lane is { Blocked: true } && lane.Head == e.LaneSeq)
                await AdvanceAsync(conn, tx, scope, e.LaneKey, e.LaneSeq, ct).ConfigureAwait(false);
            await NotifyAsync(conn, tx, scope, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public async Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await InsertOutputAsync(conn, null, scope, output, ct).ConfigureAwait(false);
    }

    public Task AppendOutputToActiveScopeAsync(string scope, InboxOutput output, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            // Recovery can emit before this incarnation has issued its first receipt.
            await EnsureScopeAsync(conn, tx, scope, ct).ConfigureAwait(false);
            if (!await LockActiveScopeAsync(conn, tx, scope, ct).ConfigureAwait(false)) return false;
            await InsertOutputAsync(conn, tx, scope, output, ct).ConfigureAwait(false);
            return true;
        }, ct);

    private async Task InsertOutputAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string scope, InboxOutput output, CancellationToken ct)
    {
        var json = InboxEntryCodec.SerializeOutput(output);
        if (!_ordered)
        {
            await using var plain = Cmd("""
                INSERT INTO autoorg_inbox_outputs (scope, envelope_id, correlation_id, output_json, emitted_at, root_envelope_id)
                VALUES (@s, @e, @c, @j::jsonb, @t, @root) ON CONFLICT (scope, envelope_id) DO NOTHING
                """, conn, tx, "root", output.RootEnvelopeId, ("s", scope), ("e", output.EnvelopeId), ("c", output.CorrelationId), ("j", json), ("t", Ts(output.EmittedAtUtc)));
            await plain.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return;
        }
        // The feed's row stays locked until commit, so numbers become visible in order and a reader can't pass one that is
        // still being written. A repeated output uses up a number; readers don't mind a missing one.
        await using var cmd = Cmd("""
            WITH feed AS (
                INSERT INTO autoorg_inbox_feeds AS f (scope, last_seq) VALUES (@s, 1)
                ON CONFLICT (scope) DO UPDATE SET last_seq = f.last_seq + 1 RETURNING last_seq)
            INSERT INTO autoorg_inbox_outputs (scope, envelope_id, correlation_id, output_json, emitted_at, root_envelope_id, seq, msg_type, size)
            SELECT @s, @e, @c, @j::jsonb, @t, @root, last_seq, @m, @size FROM feed ON CONFLICT (scope, envelope_id) DO NOTHING
            """, conn, tx, "root", output.RootEnvelopeId, ("s", scope), ("e", output.EnvelopeId), ("c", output.CorrelationId),
            ("j", json), ("t", Ts(output.EmittedAtUtc)), ("m", output.MsgType), ("size", json.Length));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = Cmd("""
            SELECT output_json::text FROM autoorg_inbox_outputs
            WHERE scope=@s AND correlation_id=@c AND emitted_at >= @since ORDER BY emitted_at, envelope_id COLLATE "C"
            """, conn, null, ("s", scope), ("c", correlationId), ("since", Ts(InboxEntryCodec.Truncate(since))));
        var list = new List<InboxOutput>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(InboxEntryCodec.ParseOutput(r.GetString(0)));
        return list;
    }

    public async Task<InboxOutputPage> ListOutputsAfterAsync(string scope, long? after, int limit, string? msgType = null, CancellationToken ct = default)
    {
        if (!_ordered) throw new NotSupportedException("This inbox store keeps no ordered feed of outputs.");
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        // One statement, so where the feed ends and what is in it are from the same moment.
        await using var cmd = Cmd("""
            SELECT f.last_seq, (SELECT COALESCE(MAX(p.value::bigint), 0) FROM jsonb_each_text(f.purged) p WHERE @m::text IS NULL OR p.key = @m), o.seq, CASE WHEN o.fits THEN o.output_json::text END FROM autoorg_inbox_feeds f
            LEFT JOIN LATERAL (
                SELECT seq, output_json, ROW_NUMBER() OVER w <= @n
                    AND COALESCE(SUM(size) OVER (w ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING), 0) < @length AS fits
                FROM (
                    SELECT seq, output_json, size FROM autoorg_inbox_outputs
                    WHERE scope = f.scope AND seq IS NOT NULL AND seq > @after AND (@m::text IS NULL OR msg_type = @m)
                    ORDER BY seq LIMIT @n + 1) p
                WINDOW w AS (ORDER BY seq)) o ON TRUE
            WHERE f.scope = @s ORDER BY o.seq
            """, conn, null, "m", msgType, ("s", scope), ("after", after ?? long.MaxValue), ("n", (long)limit), ("length", InboxOutputPage.MaxLength));
        var (last, purged, more, found) = (0L, 0L, false, new List<NumberedOutput>());
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            (last, purged) = (r.GetInt64(0), r.GetInt64(1));
            if (r.IsDBNull(2)) continue;
            if (r.IsDBNull(3)) more = true;
            else found.Add(new(r.GetInt64(2), InboxEntryCodec.ParseOutput(r.GetString(3))));
        }
        if (after is not { } from) return new([], last, false, false);
        // A place this feed never reached comes from data that was since restored from an older copy.
        return new(found, more ? found[^1].Seq : last, more, from < purged || from > last);
    }

    public Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default)
        => TxAsync(async (conn, tx) =>
        {
            var ids = new List<string>();
            await using (var pick = Cmd("""
                SELECT envelope_id FROM autoorg_inbox_entries
                WHERE scope=@s AND status='handed_off' AND handed_off_at <= NOW() - (@ms * INTERVAL '1 millisecond')
                    AND (next_attempt_at IS NULL OR next_attempt_at <= NOW())
                LIMIT 1000 FOR UPDATE SKIP LOCKED
                """, conn, tx, ("s", scope), ("ms", olderThan.TotalMilliseconds)))
            await using (var r = await pick.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false)) ids.Add(r.GetString(0));
            var now = InboxEntryCodec.Truncate(DateTimeOffset.UtcNow);
            foreach (var id in ids)
            {
                var e = (await LoadEntryAsync(conn, tx, scope, id, forUpdate: false, ct).ConfigureAwait(false))!;
                await WriteEntryAsync(conn, tx, e with { Status = InboxStatus.Completed, OutputsComplete = false, NextAttemptAtUtc = null, CompletedAtUtc = now, ExpiresAtUtc = now + retention }, ct).ConfigureAwait(false);
            }
            return ids.Count;
        }, ct);

    public async Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        int removed;
        await using (var entries = Cmd("""
            DELETE FROM autoorg_inbox_entries e WHERE (e.scope, e.envelope_id) IN (
                SELECT x.scope, x.envelope_id FROM autoorg_inbox_entries x
                WHERE x.expires_at <= NOW() AND x.status = ANY(@terminal)
                  AND NOT EXISTS (SELECT 1 FROM autoorg_inbox_lanes l
                                  WHERE l.scope = x.scope AND l.lane_key = x.lane_key AND l.blocked AND l.head_seq = x.lane_seq)
                LIMIT @n)
            """, conn, null, ("terminal", TerminalStatuses), ("n", max)))
            removed = await entries.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (!_ordered)
        {
            await using var plain = Cmd("""
                DELETE FROM autoorg_inbox_outputs WHERE (scope, envelope_id) IN (
                    SELECT scope, envelope_id FROM autoorg_inbox_outputs WHERE emitted_at <= NOW() - (@ms * INTERVAL '1 millisecond') LIMIT @n)
                """, conn, null, ("ms", outputRetention.TotalMilliseconds), ("n", Math.Max(0, max - removed)));
            return removed + await plain.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        // Readers are told of a gap before there is one, never after. One feed per statement, so that this can't wait for an
        // append that waits for this.
        var gaps = new List<(string Scope, string MsgType, long Seq)>();
        var cutoff = Ts(DateTimeOffset.UtcNow - outputRetention);
        await using (var old = Cmd("""
            SELECT scope, msg_type, MAX(seq) FROM (
                SELECT scope, msg_type, seq FROM autoorg_inbox_outputs WHERE emitted_at <= @cutoff ORDER BY emitted_at, scope, envelope_id LIMIT @n) o
            WHERE seq IS NOT NULL GROUP BY scope, msg_type
            """, conn, null, ("cutoff", cutoff), ("n", Math.Max(0, max - removed))))
        await using (var r = await old.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await r.ReadAsync(ct).ConfigureAwait(false)) gaps.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        foreach (var gone in gaps.GroupBy(g => g.Scope, StringComparer.Ordinal))
        {
            await using var mark = Cmd("""
                UPDATE autoorg_inbox_feeds f SET purged = f.purged || (
                    SELECT jsonb_object_agg(g.m, GREATEST(g.q, COALESCE((f.purged->>g.m)::bigint, 0))) FROM unnest(@m::text[], @q::bigint[]) g(m, q))
                WHERE f.scope=@s
                """, conn, null, ("s", gone.Key), ("m", gone.Select(g => g.MsgType).ToArray()), ("q", gone.Select(g => g.Seq).ToArray()));
            await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var outputs = Cmd("""
            DELETE FROM autoorg_inbox_outputs WHERE (scope, envelope_id) IN (
                SELECT o.scope, o.envelope_id FROM autoorg_inbox_outputs o LEFT JOIN autoorg_inbox_feeds f ON f.scope = o.scope
                WHERE o.emitted_at <= @cutoff AND (o.seq IS NULL OR f.scope IS NULL OR o.seq <= COALESCE((f.purged->>o.msg_type)::bigint, 0))
                ORDER BY o.emitted_at, o.scope, o.envelope_id LIMIT @n)
            """, conn, null, ("cutoff", cutoff), ("n", Math.Max(0, max - removed)));
        return removed + await outputs.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default)
        => PurgeScopeAsync(scope, retire: false, ct);

    public Task<int> RetireScopeAsync(string scope, CancellationToken ct = default)
        => PurgeScopeAsync(scope, retire: true, ct);

    private Task<int> PurgeScopeAsync(string scope, bool retire, CancellationToken ct)
        => TxAsync(async (conn, tx) =>
        {
            if (retire)
            {
                await using var mark = Cmd("""
                    INSERT INTO autoorg_inbox_scopes (scope, secret, retired) VALUES (@s, ''::bytea, TRUE)
                    ON CONFLICT (scope) DO UPDATE SET secret = EXCLUDED.secret, retired = TRUE
                    """, conn, tx, ("s", scope));
                await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            int open;
            await using (var count = Cmd("SELECT COUNT(*) FROM autoorg_inbox_entries WHERE scope=@s AND status = ANY(@open)",
                conn, tx, ("s", scope), ("open", OpenStatuses)))
                open = Convert.ToInt32(await count.ExecuteScalarAsync(ct).ConfigureAwait(false));
            // In the order that an append takes them, so that neither waits for the other: the scope, then its feed. An append
            // comes before all of this, or starts a new feed after it.
            if (!retire)
            {
                await using var clear = Cmd("DELETE FROM autoorg_inbox_scopes WHERE scope=@s AND NOT retired", conn, tx, ("s", scope));
                await clear.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            foreach (var table in (string[])[.. _ordered ? ["autoorg_inbox_feeds"] : Array.Empty<string>(), "autoorg_inbox_entries", "autoorg_inbox_lanes", "autoorg_inbox_outputs"])
            {
                await using var del = Cmd($"DELETE FROM {table} WHERE scope=@s", conn, tx, ("s", scope));
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            lock (_scopeDepth) _scopeDepth.Remove(scope);
            await NotifyAsync(conn, tx, scope, ct).ConfigureAwait(false);
            return open;
        }, ct);

    private static async Task EnsureScopeAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string scope, CancellationToken ct)
    {
        await using var ins = Cmd("INSERT INTO autoorg_inbox_scopes (scope, secret) VALUES (@s, @k) ON CONFLICT (scope) DO NOTHING",
            conn, tx, ("s", scope), ("k", RandomNumberGenerator.GetBytes(32)));
        await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await EnsureScopeAsync(conn, null, scope, ct).ConfigureAwait(false);
        await using var sel = Cmd("SELECT secret FROM autoorg_inbox_scopes WHERE scope=@s AND NOT retired", conn, null, ("s", scope));
        return await sel.ExecuteScalarAsync(ct).ConfigureAwait(false) as byte[]
            ?? throw new InvalidOperationException("Inbox scope is missing or retired.");
    }

    public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default)
    {
        CancellationToken listenToken;
        lock (_listenLock)
        {
            _listeners.Add(onReady);
            if (ct.CanBeCanceled) ct.Register(() => { lock (_listenLock) _listeners.Remove(onReady); });
            if (_listenCts is not null) return Task.CompletedTask;
            _listenCts = new CancellationTokenSource();
            listenToken = _listenCts.Token;
        }

        void FanOut(string? scope)
        {
            List<Action<string>> snapshot;
            lock (_listenLock) snapshot = [.. _listeners];
            foreach (var cb in snapshot)
            {
                try { cb(scope ?? ""); } catch { }
            }
        }

        _ = Task.Run(async () =>
        {
            while (!listenToken.IsCancellationRequested)
            {
                try
                {
                    await using var conn = await _db.OpenConnectionAsync(listenToken).ConfigureAwait(false);
                    conn.Notification += (_, e) => FanOut(e.Payload);
                    await using (var listen = new NpgsqlCommand($"LISTEN {NotifyChannel}", conn))
                        await listen.ExecuteNonQueryAsync(listenToken).ConfigureAwait(false);
                    while (!listenToken.IsCancellationRequested)
                        await conn.WaitAsync(listenToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), listenToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, listenToken);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_listenLock)
        {
            _listeners.Clear();
            try { _listenCts?.Cancel(); } catch { }
            _listenCts?.Dispose();
            _listenCts = null;
        }
    }
}
