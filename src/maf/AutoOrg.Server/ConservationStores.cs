using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>A deployment with conservation claims can't reach the store it was admitted with. Answered with a retryable 503.</summary>
internal sealed class ConservationUnavailable(
    string message = "The conservation actor store no longer matches this deployment.", Exception? inner = null)
    : Exception(message, inner);

/// <summary>Names the actor store behind a binding, so that a deployment with conservation claims never runs on another one.</summary>
internal static class ConservationStores
{
    internal static string PostgresActorStoreId(PostgresConnectionSource source)
    {
        // Replicas can use identical connection labels for different stores (e.g. localhost).
        // The provider serializes schema initialization under its transaction-scoped DDL lock.
        PostgresPersistence.ExecuteSchemaDdl(source, """
            CREATE TABLE IF NOT EXISTS autoorg_conservation_store (
                singleton BOOLEAN PRIMARY KEY CHECK (singleton),
                store_id UUID NOT NULL
            );
            INSERT INTO autoorg_conservation_store (singleton, store_id)
            VALUES (TRUE, gen_random_uuid()) ON CONFLICT (singleton) DO NOTHING;
            """);
        using var connection = source.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_database(), current_schema(), store_id FROM autoorg_conservation_store WHERE singleton";
        using var row = command.ExecuteReader();
        if (!row.Read() || row.IsDBNull(1))
            throw new InvalidOperationException("Cannot resolve the PostgreSQL actor store schema.");
        return ActorStateCodec.Digest("postgres", connection.Host!, connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            row.GetString(0), row.GetString(1), row.GetGuid(2).ToString("N"));
    }

    private static string DirectoryStoreId(string directory, bool initialize)
    {
        var marker = Path.Combine(directory, ".autoorg-conservation-id");
        if (initialize && !File.Exists(marker))
        {
            Directory.CreateDirectory(directory);
            var temporary = $"{marker}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, Guid.NewGuid().ToString("N"));
                try { File.Move(temporary, marker); }
                catch (IOException) when (File.Exists(marker)) { /* Another deployment published the ID first. */ }
            }
            finally { File.Delete(temporary); }
        }
        if (!File.Exists(marker) || !Guid.TryParseExact(AtomicFileIO.ReadAllText(marker), "N", out var id))
            throw new ConservationUnavailable();
        return id.ToString("N");
    }

    public static string ActorDirectory(ActorStoreBindingEntry? binding, string? baseDirectory)
        => Path.GetFullPath(string.IsNullOrWhiteSpace(binding?.Path) ? "data/actors" : binding.Path,
            baseDirectory ?? Directory.GetCurrentDirectory());

    internal static string ConservationStoreId(ActorStoreBindingEntry? binding, string? bindingsToml, string? baseDirectory,
        bool initialize = false)
    {
        var backend = binding?.Backend.ToLowerInvariant() ?? "in_memory";
        if (backend == "postgres")
            return PostgresActorStoreId(PostgresConnectionSource.ForBinding(binding?.Options, "actors.postgres"));

        // Every single-writer backend caches state. Even a bindings-only remount can race a final turn.
        if (backend == "in_memory") return ActorStateCodec.Digest(backend, bindingsToml ?? "");
        if (backend == "json_dir")
        {
            var directory = ActorDirectory(binding, baseDirectory);
            return ActorStateCodec.Digest(backend, directory, DirectoryStoreId(directory, initialize), bindingsToml ?? "");
        }
        var settings = binding?.Options?.OrderBy(p => p.Key, StringComparer.Ordinal)
            .SelectMany(p => new[] { p.Key, p.Value }) ?? [];
        return ActorStateCodec.Digest([backend, binding?.Path ?? "", bindingsToml ?? "", .. settings]);
    }
}
