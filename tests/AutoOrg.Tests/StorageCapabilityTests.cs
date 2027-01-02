using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Runtime;
using AutoOrg.Server;

namespace AutoOrg.Tests;

public sealed class StorageCapabilityTests
{
    // A deterministic alternative to PostgreSQL. Record which operation the host selected.
    public sealed class Alternative : IAutoOrgPlugin, IControlPlaneStorage, IStorageCapabilities
    {
        public string Name => "alternative";
        public StorageCapabilities Capabilities { get; init; } = new(SharedRegistry: true, DeferredTasks: true,
            SignatureLedger: true, OrderedInbox: true, DistributedTurns: true, Hosted: new("alt_kv", "alt_log"));
        public List<string> Calls { get; } = [];
        public void Register(ServerProviders providers)
        {
            providers.RegisterStorage(this);
            providers.RegisterActor(Name, (_, _) => throw new NotSupportedException());
            providers.RegisterInbox(Name, (_, _, _) => throw new NotSupportedException());
            providers.RegisterReminder(Name, (_, _, _) => throw new NotSupportedException());
            providers.RegisterThread(Name, (_, _) => throw new NotSupportedException());
            foreach (var backend in new[] { "alt_kv", "alt_log" })
                providers.RegisterMemory(backend, (_, _, _, _, _) => throw new NotSupportedException());
        }
        public bool IsTransient(Exception error) => false;
        public string RegisterAdoNetDriver() => throw new NotSupportedException();
        public void ValidateHosted(IReadOnlyDictionary<string, string> options, Func<string, string?> variable)
        {
            if (options.GetValueOrDefault("connection_string") != "host-settings")
                throw new InvalidOperationException("Missing alternative database settings.");
        }
        public IHostedAccountStore OpenHosted(IReadOnlyDictionary<string, string> options, IHostSealer sealer)
            => throw new InvalidOperationException("Alternative host opened.");
        public IOrgRegistryStore Registry(string connection)
        {
            Calls.Add("explicit " + connection);
            return new SharedRegistry();
        }
        public IOrgRegistryStore Registry(IReadOnlyDictionary<string, string>? options)
        {
            Calls.Add("implicit " + options!["cluster"]);
            return new SharedRegistry();
        }
        public IInboxStore OrderedInbox(IReadOnlyDictionary<string, string>? options)
        {
            Calls.Add("ordered");
            return new InMemoryInboxStore(); // Deliberately lacks distributed guarantees.
        }
        public IDeferredRoleTaskStore Tasks(IReadOnlyDictionary<string, string>? options)
        {
            Calls.Add("tasks " + options!["cluster"]);
            return new InMemoryDeferredRoleTaskStore();
        }
        public IRoleTaskSignatureLedger Ledger(IReadOnlyDictionary<string, string>? options, string scope)
        {
            Calls.Add("ledger " + scope);
            return new InMemoryRoleTaskSignatureLedger();
        }
        public string ActorStoreId(IReadOnlyDictionary<string, string>? options) => options!["cluster"];
    }

    private sealed class SharedRegistry : ISharedOrgRegistryStore
    {
        public string BackendDescription => "test";
        public Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OrgDeploymentRecord>>([]);
        public Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static readonly OrgBindingsConfig Bindings = OrgBindingsLoader.Parse("[actors]\nbackend = \"alternative\"\ncluster = \"main\"");
    private static OrgRuntimeConfig Config(ServerProviders plugins) => new(new Dictionary<string, ModelTierBinding>(),
        new Dictionary<string, DecisionTierBinding>(), ActorBinding: Bindings.Actors) { Plugins = plugins };

    [Fact]
    public void ActorBindingRoutesRegistryTasksLedgerAndIdentityByCapability()
    {
        var registry = new ServerProviders();
        var storage = new Alternative();
        storage.Register(registry);
        var config = Config(registry);
        var options = new AutoOrgServerOptions
        {
            Plugins = registry, RegistryProvider = null, RegistryConnection = null, RegistryDir = null, RegistryPostgresConn = null
        };
        using var implicitRegistry = ControlPlaneHostBuilder.CreateRegistry(options, Bindings);
        using var explicitRegistry = ControlPlaneHostBuilder.CreateRegistry(options with
            { RegistryProvider = storage.Name, RegistryConnection = "other" }, Bindings);
        Assert.IsAssignableFrom<ISharedOrgRegistryStore>(implicitRegistry);
        Assert.IsAssignableFrom<ISharedOrgRegistryStore>(explicitRegistry);
        DeferredRoleTaskInbox.Create(config, "unit");
        Assert.NotNull(RoleTaskSignatureLedgers.Create(config, "unit"));
        Assert.Equal("main", ConservationStores.ConservationStoreId(Bindings.Actors, null, null, plugins: registry));
        Assert.Throws<InvalidOperationException>(() => StorageSelection.OpenOrderedInbox(Bindings.Actors!, registry));
        Assert.Equal(["implicit main", "explicit other", "tasks main", "ledger unit", "ordered"], storage.Calls);
    }

    [Fact]
    public void IncompleteDistributedSupportFailsClosed()
    {
        var registry = new ServerProviders();
        var storage = new Alternative { Capabilities = new(DistributedTurns: true) };
        storage.Register(registry);
        var config = Config(registry);
        var options = new AutoOrgServerOptions
        {
            Plugins = registry, RegistryProvider = storage.Name, RegistryConnection = "other", RegistryPostgresConn = null, RegistryDir = null
        };
        Assert.Throws<InvalidOperationException>(() => ControlPlaneHostBuilder.CreateRegistry(options, Bindings));
        Assert.Throws<InvalidOperationException>(() => ControlPlaneHostBuilder.CreateRegistry(options with
            { RegistryProvider = null, RegistryConnection = null }, Bindings));
        Assert.Throws<InvalidOperationException>(() => StorageSelection.RequireShared(new InMemoryOrgRegistryStore()));
        Assert.Throws<InvalidOperationException>(() => StorageSelection.RequireDistributed(new InMemoryActorStateStore()));
        Assert.False(StorageSelection.SupportsSharedRetirement(new InMemoryInboxStore()));
        Assert.Throws<InvalidOperationException>(() => storage.Features().RequireHosted(storage.Name, registry.Exports));
        Assert.Throws<InvalidOperationException>(() => StorageSelection.OpenOrderedInbox(Bindings.Actors!, registry));
        Assert.Throws<InvalidOperationException>(() => DeferredRoleTaskInbox.Create(config, "unit"));
        Assert.Throws<InvalidOperationException>(() => RoleTaskSignatureLedgers.Create(config, "unit"));
        Assert.Empty(storage.Calls);
    }

    [Fact]
    public void OperatorCanChooseRegistryAndOrleansIndependently()
    {
        var options = AutoOrgServerOptions.ParseArgs(["--registry-provider", "alternative", "--registry-connection", "cluster",
            "--orleans-provider", "ado:other"]) with { OrleansStorageConn = "cluster" };
        Assert.Equal("alternative", options.RegistryProvider);
        Assert.Equal("cluster", options.RegistryConnection);
        Assert.Equal("other", options.OrleansStorageProvider);
        Assert.Throws<ArgumentException>(() => (options with { OrleansStorageConn = null }).EffectiveOrleansProvider);
        Assert.Throws<ArgumentException>(() => ControlPlaneHostBuilder.CreateRegistry(options with { RegistryConnection = null }, null));
    }
}
