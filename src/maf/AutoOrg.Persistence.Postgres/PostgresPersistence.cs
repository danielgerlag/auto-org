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
    public static void Register()
    {
        MemoryBackendFactory.Register("postgres_kv", (storeName, kind, binding, _, _) =>
            new PostgresKvMemoryBackend(storeName, kind, PostgresConnectionSource.ForBinding(binding.Options, "postgres_kv")));

        MemoryBackendFactory.Register("postgres_log", (storeName, _, binding, _, _) =>
            new PostgresHashLogMemoryBackend(storeName, PostgresConnectionSource.ForBinding(binding.Options, "postgres_log")));

        MemoryBackendFactory.Register("postgres_pgvector", (storeName, _, binding, _, embedder) =>
        {
            var dims = binding.Options is not null && binding.Options.TryGetValue("dimensions", out var ds) && int.TryParse(ds, out var d) ? d : 1536;
            return new PostgresPgVectorMemoryBackend(storeName, PostgresConnectionSource.ForBinding(binding.Options, "postgres_pgvector"), embedder, binding.Deployment, dims);
        });

        ActorStateStoreFactory.Register("postgres", (binding, _) =>
            new PostgresActorStateStore(PostgresConnectionSource.ForBinding(binding.Options, "actors.postgres")));

        ReminderStoreFactory.Register("postgres", (binding, _) =>
            new PostgresReminderStore(PostgresConnectionSource.ForBinding(binding.Options, "reminders.postgres")));

        AgentThreadStoreFactory.Register("postgres", (binding, _) =>
        {
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
            return new PostgresAgentThreadStore(PostgresConnectionSource.ForBinding(binding.Options, "threads.postgres"), ttl);
        });
    }

    public static void ExecuteSchemaDdl(PostgresConnectionSource db, string ddl)
    {
        using var conn = db.CreateConnection();
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('autoorg:schema_ddl'))", conn, tx))
            lockCmd.ExecuteNonQuery();
        using (var cmd = new NpgsqlCommand(ddl, conn, tx))
            cmd.ExecuteNonQuery();
        tx.Commit();
    }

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
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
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
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<string> ReadAll()
    {
        using var conn = _db.CreateConnection();
        conn.Open();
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
            using var conn = _db.CreateConnection();
            conn.Open();
            using var cmd = new NpgsqlCommand("SELECT content FROM autoorg_memory_kv WHERE store_name=@s AND entry_key=@k", conn);
            cmd.Parameters.AddWithValue("s", StoreName); cmd.Parameters.AddWithValue("k", queryText.Trim());
            if (cmd.ExecuteScalar() is string content) return [$"{queryText.Trim()}={content}"];
        }
        return ReadAll().OrderByDescending(c => LexicalSimilarity.Score(queryText, c)).Take(topK).ToList();
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = new NpgsqlCommand("INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (@s, @a, @c)", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.Parameters.AddWithValue("a", author);
        cmd.Parameters.AddWithValue("c", content);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
    {
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = new NpgsqlCommand("SELECT author, content FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        var list = new List<(string, string)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    public void ClearStaged()
    {
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = new NpgsqlCommand("DELETE FROM autoorg_memory_staged WHERE store_name = @s", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.ExecuteNonQuery();
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        var staged = new List<(long Id, string Author, string Entry)>();
        using (var conn = _db.CreateConnection())
        {
            conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS autoorg_audit_log (
                id BIGSERIAL PRIMARY KEY,
                store_name TEXT NOT NULL,
                author TEXT NOT NULL,
                content TEXT NOT NULL,
                prev_hash TEXT NOT NULL,
                entry_hash TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<string> ReadAll()
    {
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = new NpgsqlCommand("INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (@s, @a, @c)", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.Parameters.AddWithValue("a", author);
        cmd.Parameters.AddWithValue("c", content);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
    {
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = new NpgsqlCommand("SELECT author, content FROM autoorg_memory_staged WHERE store_name = @s ORDER BY id", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        var list = new List<(string, string)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    public void ClearStaged()
    {
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = new NpgsqlCommand("DELETE FROM autoorg_memory_staged WHERE store_name = @s", conn);
        cmd.Parameters.AddWithValue("s", StoreName);
        cmd.ExecuteNonQuery();
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        var staged = new List<(long Id, string Author, string Entry)>();
        using (var conn = _db.CreateConnection())
        {
            conn.Open();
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
        using (var conn = _db.CreateConnection())
        {
            conn.Open();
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
        using (var conn = _db.CreateConnection())
        {
            conn.Open();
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "SELECT payload_json::text FROM autoorg_actors WHERE actor_name = @a AND actor_key = @k", conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return ActorStateCodec.DeserializeEntry(raw, actor);
    }

    public async Task<IAsyncDisposable> AcquireDistributedLockAsync(
        string actorName,
        string key,
        CancellationToken ct = default)
    {
        var lockKey = $"autoorg:actor:{actorName}:{key}";
        var conn = _db.CreateConnection();
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_lock(hashtext(@k))", conn);
            cmd.Parameters.AddWithValue("k", lockKey);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return new PgAdvisoryLockHandle(conn, lockKey);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class PgAdvisoryLockHandle(NpgsqlConnection conn, string lockKey) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@k))", conn);
                cmd.Parameters.AddWithValue("k", lockKey);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch { /* connection close releases session advisory lock automatically */ }
            finally
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
        IReadOnlyDictionary<string, ActorDecl> actors,
        CancellationToken ct = default)
    {
        var list = new List<ActorPersistedEntry>();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT payload_json::text FROM autoorg_actors", conn);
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT payload_json::text
            FROM autoorg_actors
            WHERE EXISTS (
                SELECT 1 FROM jsonb_array_elements(payload_json->'pending_batches') batch
                WHERE (batch->>'created_at_utc')::timestamptz <= NOW() - (@sec * INTERVAL '1 second')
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
            if (entry is not null)
                list.Add(entry with { PendingBatches = entry.PendingBatches.Where(b => b.CreatedAtUtc <= DateTimeOffset.UtcNow - minAge).ToArray() });
        }
        return list;
    }

    public async Task CommitAsync(
        string actorName,
        string key,
        ActorInstanceState state,
        ActorDeliveryBatch? batch = null,
        CancellationToken ct = default)
    {
        var payload = ActorStateCodec.SerializeEntry(new(actorName, key, state, batch is null ? [] : [batch]));
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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

    public async Task AcknowledgeAsync(
        string actorName,
        string key,
        string batchId,
        CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            WITH acked AS (
                UPDATE autoorg_actors
                SET payload_json = jsonb_set(payload_json, '{pending_batches}',
                    COALESCE((SELECT jsonb_agg(b) FROM jsonb_array_elements(payload_json->'pending_batches') b
                        WHERE b->>'batch_id' <> @id), '[]'::jsonb))
                WHERE actor_name = @a AND actor_key = @k
                RETURNING 1)
            DELETE FROM autoorg_outbox_claims
            WHERE actor_name = @a AND actor_key = @k AND batch_id = @id
            """, conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("id", batchId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> TryClaimBatchAsync(
        string actorName,
        string key,
        string batchId,
        string owner,
        TimeSpan lease,
        CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS autoorg_threads (
                agent_name TEXT NOT NULL,
                thread_key TEXT NOT NULL,
                session_json JSONB NOT NULL,
                saved_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (agent_name, thread_key)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
            await DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
            return null;
        }
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public async Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
        using var conn = _db.CreateConnection();
        conn.Open();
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("DELETE FROM autoorg_threads WHERE agent_name = @a AND thread_key = @k", conn);
        cmd.Parameters.AddWithValue("a", agentName);
        cmd.Parameters.AddWithValue("k", threadKey);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var lockKey = $"autoorg:thread:{agentName}:{threadKey}";
        var conn = _db.CreateConnection();
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_lock(hashtext(@k))", conn);
            cmd.Parameters.AddWithValue("k", lockKey);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return new PgThreadAdvisoryLockHandle(conn, lockKey);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class PgThreadAdvisoryLockHandle(NpgsqlConnection conn, string lockKey) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@k))", conn);
                cmd.Parameters.AddWithValue("k", lockKey);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch { /* connection close releases session advisory lock automatically */ }
            finally
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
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
        using var conn = _db.CreateConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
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
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task<BudgetReservationResult> TryReserveAsync(string correlationId, long reserveCents, long maxCents, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        if (reserveCents < 0 || maxCents < 0)
            throw new ArgumentOutOfRangeException(nameof(reserveCents), "Budget amounts must be non-negative.");
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
/// PostgreSQL durable reminder store for `.aorg` `schedule_reminder` / `cancel_reminder` / `on reminder`.
/// Uses `SELECT ... FOR UPDATE SKIP LOCKED` for multi-pod once-only claim, O(1) B-tree `MIN(next_due_at)`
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
            ALTER TABLE autoorg_reminders ADD COLUMN IF NOT EXISTS schedule_id TEXT NOT NULL DEFAULT '';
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
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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

        await using (var nCmd = new NpgsqlCommand("SELECT pg_notify(@ch, @payload)", conn, tx))
        {
            nCmd.Parameters.AddWithValue("ch", NotifyChannel);
            nCmd.Parameters.AddWithValue("payload", actorName);
            await nCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            "DELETE FROM autoorg_reminders WHERE actor_name = @a AND actor_key = @k AND reminder_name = @r", conn);
        cmd.Parameters.AddWithValue("a", actorName);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("r", reminderName);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
                    await using var conn = _db.CreateConnection();
                    await conn.OpenAsync(listenToken).ConfigureAwait(false);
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

    public async Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var claimed = new List<(string Actor, string Key, string Name, string Corr, string SchedId, long? PeriodMs, long NextSeq)>();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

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
        await using (var sel = new NpgsqlCommand(sql, conn, tx))
        {
            if (actorPrefix is not null) sel.Parameters.AddWithValue("pfx", actorPrefix);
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

        foreach (var item in claimed)
        {
            if (item.PeriodMs is { } pms and > 0)
            {
                await using var upd = new NpgsqlCommand("""
                    UPDATE autoorg_reminders
                    SET tick_seq = @seq, next_due_at = NOW() + (@pms * INTERVAL '1 millisecond')
                    WHERE actor_name = @a AND actor_key = @k AND reminder_name = @r
                    """, conn, tx);
                upd.Parameters.AddWithValue("seq", item.NextSeq);
                upd.Parameters.AddWithValue("pms", pms);
                upd.Parameters.AddWithValue("a", item.Actor);
                upd.Parameters.AddWithValue("k", item.Key);
                upd.Parameters.AddWithValue("r", item.Name);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await using var del = new NpgsqlCommand(
                    "DELETE FROM autoorg_reminders WHERE actor_name = @a AND actor_key = @k AND reminder_name = @r",
                    conn, tx);
                del.Parameters.AddWithValue("a", item.Actor);
                del.Parameters.AddWithValue("k", item.Key);
                del.Parameters.AddWithValue("r", item.Name);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return claimed.Select(c => new DueReminderTick(c.Actor, c.Key, c.Name, c.Corr, c.NextSeq, c.SchedId)).ToList();
    }

    public async Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var list = new List<ScheduledReminderInfo>();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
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
