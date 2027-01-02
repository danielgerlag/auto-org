using AutoOrg.Plugin.Abstractions;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;
using AutoOrg.Server;

namespace AutoOrg.Tests;

public sealed class PluginLifetimeTests
{
    private sealed class Resource(List<string> events, string name, bool failStart = false, bool failStop = false, bool timeout = false) : IPluginLifecycle
    {
        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            events.Add("start " + name);
            if (timeout) throw new TimeoutException("plugin not ready");
            if (failStart) throw new InvalidOperationException("failed start");
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            events.Add("stop " + name);
            if (failStop) throw new InvalidOperationException("failed stop");
            return ValueTask.CompletedTask;
        }
    }

    private static AutoOrgServerOptions Options(Action<ServerProviders> configure) => new()
    {
        Mode = "api", BindHost = "127.0.0.1", ClusterMode = "none", ConfigurePlugins = configure
    };

    [Fact]
    public async Task HostedRetryStopsPartialResourcesBeforeReadingFreshOptions()
    {
        var events = new List<string>();
        var attempts = 0;
        HostedOptions Read()
        {
            events.Add($"read {++attempts}");
            var plugins = new ServerProviders();
            plugins.RegisterLifecycle(new Resource(events, "pool"));
            plugins.RegisterLifecycle(new Resource(events, "worker", timeout: attempts == 1, failStart: attempts > 1));
            return new HostedOptions
            {
                Plugins = plugins, Policy = HostedPluginPolicy.Create(plugins, "none"),
                Origin = "http://localhost", StorageOptions = new Dictionary<string, string>(),
                Sealer = new SecretSealer([Convert.ToBase64String(new byte[32])]),
                Issuer = "issuer", Audience = "audience", ClientId = "id", ClientSecret = "test"
            };
        }
        await using (var lifetime = new PluginLifetime())
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                HostedHost.OpenAsync(lifetime, Read, TimeSpan.FromSeconds(30)));
            Assert.Equal("failed start", error.Message);
        }
        Assert.Equal(["read 1", "start pool", "start worker", "stop worker", "stop pool",
                      "read 2", "start pool", "start worker", "stop worker", "stop pool"], events);
    }

    [Fact]
    public async Task HostsOwnSeparateResourcesAndStopInReverseOrder()
    {
        var events = new List<string>();
        var options = Options(p =>
        {
            p.RegisterLifecycle(new Resource(events, "one"));
            p.RegisterLifecycle(new Resource(events, "two"));
        });
        await using (var first = await ApplianceHostBuilder.BuildAsync(options))
        {
            Assert.Equal(["start one", "start two"], events);
            await using (var second = await ApplianceHostBuilder.BuildAsync(options))
                Assert.Equal(["start one", "start two", "start one", "start two"], events);
            Assert.Equal(["stop two", "stop one"], events.Skip(4));
        }
        Assert.Equal(["stop two", "stop one", "stop two", "stop one"], events.Skip(4));
    }

    [Fact]
    public async Task StartupFailureRollsBackPartialResourcesEvenWhenStopThrows()
    {
        var events = new List<string>();
        var options = Options(p =>
        {
            p.RegisterLifecycle(new Resource(events, "one"));
            p.RegisterLifecycle(new Resource(events, "two", failStart: true, failStop: true));
            p.RegisterLifecycle(new Resource(events, "three"));
        });
        var error = await Assert.ThrowsAsync<AggregateException>(() => ApplianceHostBuilder.BuildAsync(options));
        Assert.Equal(["failed start", "failed stop"], error.Flatten().InnerExceptions.Select(e => e.Message));
        Assert.Equal(["start one", "start two", "stop two", "stop one"], events);
    }

    [Fact]
    public async Task InvalidHostRollsBackStartedResources()
    {
        var events = new List<string>();
        var options = Options(p => p.RegisterLifecycle(new Resource(events, "one"))) with { Port = 0 };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ApplianceHostBuilder.BuildAsync(options));
        Assert.Equal(["start one", "stop one"], events);
    }

    [Fact]
    public void RejectsDuplicateOrUnscopedLifecycles()
    {
        var providers = new ServerProviders();
        var resource = new Resource([], "one");
        providers.RegisterLifecycle(resource);
        Assert.Throws<InvalidOperationException>(() => providers.RegisterLifecycle(resource));
        Assert.Throws<InvalidOperationException>(() => RuntimeProviders.Global.RegisterLifecycle(resource));
    }

    public sealed class Storage : IAutoOrgPlugin, IControlPlaneStorage, IPluginLifecycle
    {
        private bool _active;
        public string Name => "custom";
        public void Register(ServerProviders providers)
        {
            providers.RegisterStorage(this);
            providers.RegisterLifecycle(this);
        }
        public ValueTask StartAsync(CancellationToken cancellationToken) { _active = true; return ValueTask.CompletedTask; }
        public ValueTask StopAsync(CancellationToken cancellationToken) { _active = false; return ValueTask.CompletedTask; }
        public bool IsTransient(Exception error) => _active && error is System.Data.Common.DbException { SqlState: "XX999" };
        public string RegisterAdoNetDriver() => throw new NotSupportedException();
        public void ValidateHosted(IReadOnlyDictionary<string, string> options, Func<string, string?> variable) => throw new NotSupportedException();
        public IHostedAccountStore OpenHosted(IReadOnlyDictionary<string, string> options, IHostSealer sealer) => throw new NotSupportedException();
        public IOrgRegistryStore Registry(string connection) => throw new NotSupportedException();
        public IOrgRegistryStore Registry(IReadOnlyDictionary<string, string>? options) => throw new NotSupportedException();
        public IInboxStore OrderedInbox(IReadOnlyDictionary<string, string>? options) => throw new NotSupportedException();
        public IDeferredRoleTaskStore Tasks(IReadOnlyDictionary<string, string>? options) => throw new NotSupportedException();
        public IRoleTaskSignatureLedger Ledger(IReadOnlyDictionary<string, string>? options, string scope) => throw new NotSupportedException();
        public string ActorStoreId(IReadOnlyDictionary<string, string>? options) => throw new NotSupportedException();
    }
}
