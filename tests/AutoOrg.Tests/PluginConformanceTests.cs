using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Plugin.Testing;
using AutoOrg.Runtime;
using AutoOrg.Runtime.OpenRouter;

namespace AutoOrg.Tests;

public sealed class PluginConformanceTests
{
    private sealed class DeletesOnOverwrite : IMemoryStoreBackend
    {
        private readonly Dictionary<string, string> _values = new();
        public string StoreName => "broken";
        public MemoryKind Kind => MemoryKind.Kv;
        public string BackendDescription => "Deletes a key on the second write";
        public IReadOnlyList<string> ReadAll() => _values.Values.ToArray();
        public void WriteOrAppend(string? key, string content, string author)
        {
            if (!_values.TryAdd(key!, content)) _values.Remove(key!);
        }
        public IReadOnlyList<string> Query(string queryText, int topK = 5) => throw new NotSupportedException();
        public void Propose(string content, string author) => throw new NotSupportedException();
        public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() => throw new NotSupportedException();
        public int CurateStaged(Func<string, bool>? filter = null) => throw new NotSupportedException();
        public void ClearStaged() => throw new NotSupportedException();
    }

    [Fact]
    public void KeyValueRejectsDeletionInsteadOfReplacement()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ProviderChecks.KeyValue(
            new DeletesOnOverwrite(), new InMemoryStoreBackend("other", MemoryKind.Kv)));
        Assert.Contains("lost the replacement value", error.Message);
    }

    private sealed class Fixture(List<string> log, int id) : IPlugin<IRuntimeRegistrar>, IPluginLifecycle
    {
        public void Register(IRuntimeRegistrar registrar)
        {
            registrar.RegisterLifecycle(this);
            registrar.RegisterMemory("test_kv", (name, kind, binding, _, _) => binding.Path is null
                ? new InMemoryStoreBackend(name, kind) : throw new OrgBindingsValidationException("No path allowed."));
        }

        public ValueTask StartAsync(CancellationToken ct) { log.Add($"start {id}"); return default; }
        public ValueTask StopAsync(CancellationToken ct) { log.Add($"stop {id}"); return default; }
    }

    [Fact]
    public async Task RegistrationAndHostOwnership()
    {
        List<string> log = [];
        var id = 0;
        await PluginChecks.HostsAsync(() => new Fixture(log, ++id), ["memory:test_kv"], (a, b) =>
        {
            static IMemoryStoreBackend Open(ServerProviders p, string? path = null) =>
                MemoryBackendFactory.Create("board", MemoryKind.Kv, new("test_kv", path), ".", null, p);
            ProviderChecks.KeyValue(Open(a), Open(b));
            PluginChecks.Rejects<OrgBindingsValidationException>(() => Open(a, "invalid"));
            return Task.CompletedTask;
        });
        Assert.Equal(["start 1", "start 2", "stop 2", "stop 1"], log);
    }

    [Fact]
    public async Task DetectsSharedInstancesAndWrongExports()
    {
        var shared = new Fixture([], 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PluginChecks.HostsAsync(() => shared, ["memory:test_kv"], (_, _) => Task.CompletedTask));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PluginChecks.HostsAsync(() => new Fixture([], 1), ["memory:other"], (_, _) => Task.CompletedTask));
        var store = new InMemoryStoreBackend("test", MemoryKind.Kv);
        Assert.Throws<InvalidOperationException>(() => ProviderChecks.KeyValue(store, store));
    }

    [Fact]
    public async Task RuntimeProvidersRoundTrip()
    {
        await ProviderChecks.ActorAsync(new InMemoryActorStateStore());
        await ProviderChecks.ReminderAsync(new InMemoryReminderStore());
        await ProviderChecks.InboxAsync(new InMemoryInboxStore());
        await ProviderChecks.ThreadAsync(new InMemoryAgentThreadStore());
        await ProviderChecks.FileAsync(new InMemoryFileStore());
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var context = new SandboxProviderContext(new(RootDir: temp.FullName), temp.FullName,
                new ThreadBackedSandboxLeaseStore(new InMemoryAgentThreadStore()), null, "node");
            await using var sandbox = new LocalDirSandboxProvider(context);
            await ProviderChecks.SandboxAsync(sandbox, new("test"));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ModelMessagingAndStorage()
    {
        var tier = new ModelTierBinding("test", Provider: "openrouter");
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding> { ["tier"] = tier },
            new Dictionary<string, DecisionTierBinding>(), Providers: OrgRuntimeConfig.Section("openrouter", ("api_key", "test-only")));
        await ProviderChecks.ModelAsync(new OpenRouterDriverFactory(), config);
        var factory = new MessagingHostTests.Factory();
        var options = new Dictionary<string, string>();
        await ProviderChecks.MessagingAsync(factory, new("bus", factory.Provider, options),
            new("out", "bus", "Ping", options), new("msg", [1], options, options));
        Assert.Equal(("out", "msg"), Assert.Single(factory.Instance.Sends));
        var server = new ServerProviders();
        new AutoOrg.Plugin.Postgres.Plugin().Register(server);
        ProviderChecks.Storage(server.Storage["postgres"], server.Exports,
            new Npgsql.NpgsqlException("transient"), new InvalidOperationException());
    }
}
