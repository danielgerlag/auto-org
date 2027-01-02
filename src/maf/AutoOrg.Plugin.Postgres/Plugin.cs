using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Npgsql;

namespace AutoOrg.Plugin.Postgres;

public sealed class Plugin : IAutoOrgPlugin, IControlPlaneStorage, IStorageCapabilities
{
    public string Name => "postgres";
    public StorageCapabilities Capabilities { get; } = new(SharedRegistry: true, DeferredTasks: true,
        SignatureLedger: true, OrderedInbox: true, DistributedTurns: true, AdoNet: true,
        Hosted: new("postgres_kv", "postgres_log"));

    public void Register(ServerProviders providers)
    {
        PostgresPersistence.RegisterStores(providers);
        providers.RegisterStorage(this);
    }

    // Orleans resolves the invariant by assembly name in the default load context.
    private static readonly Lazy<string> Driver = new(() =>
    {
        var assembly = typeof(NpgsqlFactory).Assembly;
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (_, name) =>
            name.Name == assembly.GetName().Name ? assembly : null;
        System.Data.Common.DbProviderFactories.RegisterFactory("Npgsql", NpgsqlFactory.Instance);
        return "Npgsql";
    });

    public string RegisterAdoNetDriver() => Driver.Value;
    public bool IsTransient(Exception error)
    {
        // Use the standard DbException view so diagnostics also work across load contexts.
        if (error is System.Data.Common.DbException { SqlState: { } state })
            return state.StartsWith("08", StringComparison.Ordinal)
                || state.StartsWith("53", StringComparison.Ordinal)
                || state.StartsWith("57P", StringComparison.Ordinal)
                || state is "40001" or "40P01";
        return error is NpgsqlException;
    }

    public void ValidateHosted(IReadOnlyDictionary<string, string> options, Func<string, string?> variable)
        => PostgresConnectionSettings.Resolve(options, "the hosted server", variable);
    public IHostedAccountStore OpenHosted(IReadOnlyDictionary<string, string> options, IHostSealer sealer)
        => new HostedDatabase(options, sealer);
    public IOrgRegistryStore Registry(string connection) => new PostgresOrgRegistryStore(connection);
    public IOrgRegistryStore Registry(IReadOnlyDictionary<string, string>? options)
        => new PostgresOrgRegistryStore(PostgresConnectionSource.ForBinding(options, "org registry ([actors] postgres)"));
    public IInboxStore OrderedInbox(IReadOnlyDictionary<string, string>? options)
        => new PostgresInboxStore(PostgresConnectionSource.ForBinding(options, "inbox.postgres"), orderedOutputs: true);
    public IDeferredRoleTaskStore Tasks(IReadOnlyDictionary<string, string>? options)
        => new PostgresDeferredRoleTaskStore(PostgresConnectionSource.ForBinding(options, "role_tasks.postgres"));
    public IRoleTaskSignatureLedger Ledger(IReadOnlyDictionary<string, string>? options, string scope)
        => new PostgresRoleTaskSignatureLedger(PostgresConnectionSource.ForBinding(options, "role_tasks.postgres"), scope);
    public string ActorStoreId(IReadOnlyDictionary<string, string>? options)
        => PostgresActorStoreId(PostgresConnectionSource.ForBinding(options, "actors.postgres"));

    public static string PostgresActorStoreId(PostgresConnectionSource source)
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

}
