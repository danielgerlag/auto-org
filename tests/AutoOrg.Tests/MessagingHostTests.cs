using System.Net.Http.Json;
using System.Runtime.Loader;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

public sealed class MessagingHostTests : IDisposable
{
    private const string Source = """
        org Bridge version "1.0"
        msg Inbound(id: Id, n: Int)
        msg Done(id: Id, n: Int)
        actor Desk[id: Id] {
          state { last = 0 }
          on m: Inbound from Client {
            last = m.n
            emit Done(m.id, last) -> External
          }
        }
        """;
    private const string Toml = """
        [actors]
        backend = "json_dir"
        [messaging.bus]
        provider = "fixture"
        [inputs.source]
        connection = "bus"
        message = "Inbound"
        target = "Desk"
        sender = "Client"
        [outputs.first]
        connection = "bus"
        message = "Done"
        [outputs.second]
        connection = "bus"
        message = "Done"
        """;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private readonly OrgBundle _bundle = OrgBundle.Build(AorgParser.Parse(Source), Source,
        new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
    public void Dispose() => _temp.Delete(true);

    public sealed class Factory : IMessagingProviderFactory
    {
        public string Provider => "fixture";
        public Provider Instance { get; } = new();
        public void Validate(MessagingConnection connection, IEnumerable<MessagingInput> inputs, IEnumerable<MessagingOutput> outputs)
        {
            if (connection.Options.ContainsKey("invalid"))
                throw new OrgBindingsValidationException("Invalid fixture settings.");
        }
        public IMessagingProvider Create(MessagingConnection connection)
        {
            Instance.Journal = connection.Options.GetValueOrDefault("journal");
            return Instance;
        }
    }

    public sealed class Provider : IMessagingProvider
    {
        public Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> Admit { get; private set; } = null!;
        public List<(string Name, string Id)> Sends { get; } = [];
        public bool Fail { get; set; }
        public int Starts { get; private set; }
        public Action? DuringSend { get; set; }
        public string? Journal { get; set; }
        private void Record(string action)
        {
            if (Journal is not null) File.AppendAllText(Journal, action + "\n");
        }
        public Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
            CancellationToken cancellationToken)
        {
            Starts++;
            if (input.Options.ContainsKey("fail")) throw new IOException("queue unavailable");
            Admit = admit;
            Record("started");
            cancellationToken.Register(() => Record("stopped"));
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
        public Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
        {
            Sends.Add((output.Name, message.Id));
            Record(output.Name);
            DuringSend?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Fail && output.Name == "first") throw new IOException("no confirmation\r\nresponse body");
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            Record("closed");
            return ValueTask.CompletedTask;
        }
    }

    private OrgRuntimeConfig Config => OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(Toml), _bundle.Spec, _temp.FullName);
    private Task<MessagingHost> Open(OrgRuntimeConfig config, Factory factory) =>
        MessagingHost.OpenAsync(_bundle.Spec, config.Messaging!, new Dictionary<string, IMessagingProviderFactory> { ["fixture"] = factory });

    [Fact]
    public async Task EngineChecksTheActualBundleAndWrappedStoreBeforeStarting()
    {
        var config = Config;
        await using var host = await Open(config, new Factory());
        const string source = """
            org Bridge version "1.0"
            msg Inbound(id: Id, n: Int)
            msg Done(id: Id, n: Int)
            stateless actor Desk {
              on m: Inbound from Client { emit Done(m.id, m.n) -> External }
            }
            """;
        var stateless = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        Assert.Contains("stateful actor", Assert.Throws<OrgBindingsValidationException>(() =>
            new OrgFabricEngine(host, stateless, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler())).Message);
        var wrapped = new NamespacedActorStateStore("org", new InMemoryActorStateStore());
        Assert.Contains("persistent actor storage", Assert.Throws<OrgBindingsValidationException>(() =>
            new OrgFabricEngine(host, _bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler(),
                actorStateStore: wrapped)).Message);
    }

    [Fact]
    public async Task TwoConsumersShareOneAdmissionWithPythonCompatibleIdentity()
    {
        const string source = """
            org PersistPyTest version "1.0"
            msg PayOrder(order_id: Id, amount_usd: Int)
            actor OrderActor[order_id: Id] {
              state { amount = 0 }
              on p: PayOrder from Client { amount = p.amount_usd }
            }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var config = OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse("""
            [messaging.main]
            provider = "fixture"
            [inputs.orders]
            connection = "main"
            message = "PayOrder"
            target = "OrderActor"
            sender = "Client"
            """), bundle.Spec, null);
        var documents = new InMemoryInboxDocumentStore();
        var a = new Factory();
        var b = new Factory();
        Task<MessagingHost> Consumer(Factory factory) => MessagingHost.OpenAsync(bundle.Spec, config.Messaging!,
            new Dictionary<string, IMessagingProviderFactory> { ["fixture"] = factory });
        await using var first = await Consumer(a);
        await using var second = await Consumer(b);
        await using var one = new OrgFabricEngine(first, bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
        await using var two = new OrgFabricEngine(second, bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
        await using var left = new IngressInbox(one, new DocumentInboxStore(documents), null, podId: "a");
        await using var right = new IngressInbox(two, new DocumentInboxStore(documents), null, podId: "b");
        left.Dispatcher.Paused = right.Dispatcher.Paused = true;
        using var stop = new CancellationTokenSource();
        var consumers = Task.WhenAll(first.RunAsync(left, stop.Token), second.RunAsync(right, stop.Token));
        Task<AdmissionDisposition> Send(Factory consumer, string body) => consumer.Instance.Admit(
            new BrokerMessage("é;3", Encoding.UTF8.GetBytes(body), new Dictionary<string, string>(), new Dictionary<string, string>()), stop.Token);
        try
        {
            var results = await Task.WhenAll(
                Send(a, """{"order_id":"A","amount_usd":3}"""),
                Send(b, """{"amount_usd":3,"order_id":"A"}"""));
            Assert.All(results, result => Assert.Equal(AdmissionDisposition.Accept, result));
            Assert.Equal(AdmissionDisposition.Reject, await Send(b, """{"amount_usd":4,"order_id":"A"}"""));
            var entry = Assert.Single((await right.Store.ListAsync(right.Scope, null, null, 10)).Entries);
            Assert.Equal("mb_ed907a126e3acc9087459828b2e261583f795455db598fbeb0a208d845048a60", entry.EnvelopeId);
            Assert.Equal("ab3e3151a0a72a9939165fb8fbf4cced53ee7f315cfff1aecf8008e54b544af8", entry.Admission.BodySha256);
        }
        finally
        {
            stop.Cancel();
            await consumers;
        }
    }

    [Theory]
    [InlineData("degraded", 1)]
    [InlineData("restart", 2)]
    public async Task ConsumerFailureIsIsolatedWhenConfigured(string policy, int expectedStarts)
    {
        var config = OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(
            Toml.Replace("[inputs.source]", "[inputs.source]\nfail = true")), _bundle.Spec, _temp.FullName);
        var factory = new Factory();
        await using var host = await Open(config, factory);
        host.FailurePolicies = AutoOrgServerOptions.ParseArgs(["--input-failure", $"source={policy}"]).InputFailures;
        await using var engine = new OrgFabricEngine(host, _bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
        await using var inbox = new IngressInbox(engine, InboxStoreFactory.Create(config.ActorBinding, config.BaseDirectory),
            null, ownsStore: true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        host.Warning += _ => { if (factory.Instance.Starts == expectedStarts) stop.Cancel(); };
        await host.RunAsync(inbox, stop.Token);
        Assert.Equal(expectedStarts, factory.Instance.Starts);
        Assert.Equal(1, host.UnavailableInputs);
    }

    [Fact]
    public async Task AdmissionSettlesOnlyAfterDurableWriteAndDeduplicatesAcrossRestart()
    {
        var config = Config;
        var factory = new Factory();
        await using var host = await Open(config, factory);
        await using var engine = new OrgFabricEngine(host, _bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
        for (int pass = 0; pass < 2; pass++)
        {
            await using var inbox = new IngressInbox(engine, InboxStoreFactory.Create(config.ActorBinding, config.BaseDirectory),
                null, ownsStore: true);
            inbox.Dispatcher.Paused = true;
            using var stop = new CancellationTokenSource();
            var run = host.RunAsync(inbox, stop.Token);
            Task<AdmissionDisposition> Submit(string body) => factory.Instance.Admit(
                new BrokerMessage("a;b", Encoding.UTF8.GetBytes(body), new Dictionary<string, string>(), new Dictionary<string, string>()), stop.Token);
            const string body = """{"id":"K","n":5}""";
            Assert.Equal(AdmissionDisposition.Reject, await Submit("not json"));
            Assert.Equal(AdmissionDisposition.Accept, await Submit(body));
            Assert.Equal(AdmissionDisposition.Reject, await Submit("""{"id":"K","n":6}"""));
            var entry = await inbox.Store.GetAsync("Bridge", "mb_" + InboxEntryCodec.Sha256Hex("6:Bridge;3:bus;6:source;3:a;b"));
            Assert.Equal(InboxStatus.Queued, entry!.Status);
            await inbox.StopAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(AdmissionDisposition.Retry, await Submit(body));
            stop.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task ShutdownDefersUnconfirmedSendWithoutChargingAnAttempt()
    {
        var config = Config;
        var factory = new Factory();
        using var stopping = new CancellationTokenSource();
        factory.Instance.DuringSend = stopping.Cancel;
        await using (var host = await Open(config, factory))
        {
            host.ApplicationStopping = stopping.Token;
            await using var engine = new OrgFabricEngine(host, _bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
            await engine.SubmitExternalAsync("corr", "Client", "Desk", "Inbound", new() { ["id"] = "K", ["n"] = 5 }, "root");
            var state = await engine.ActorStore.LoadOneAsync("Desk", "K", _bundle.Spec.Actors[0]);
            var pending = Assert.Single(state!.PendingBatches);
            Assert.Equal(0, pending.Attempts);
            Assert.Null(pending.FirstFailedAtUtc);
        }
        var first = Assert.Single(factory.Instance.Sends);
        var replacement = new Factory();
        await using var reopened = await Open(config, replacement);
        await using var restarted = new OrgFabricEngine(reopened, _bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());
        Assert.Equal(1, await restarted.RecoverPendingOutboxesAsync());
        Assert.Contains(first, replacement.Instance.Sends);
        Assert.Single(restarted.GetExternalOutputs());
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task PartialFanoutRemainsPendingAndReplaysStableIdsAfterRestart()
    {
        var config = Config;
        var factory = new Factory();
        var clock = new Clock();
        await using var host = await Open(config, factory);
        OrgFabricEngine Engine() => new(host, _bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler(),
            timeProvider: clock);
        var warnings = new List<string>();
        host.Warning += _ => throw new InvalidOperationException("broken logger");
        host.Warning += warnings.Add;
        factory.Instance.Fail = true;
        await using (var engine = Engine())
        {
            var error = await Record.ExceptionAsync(() => engine.SubmitExternalAsync("corr", "Client", "Desk", "Inbound",
                new() { ["id"] = "K", ["n"] = 5 }, "root"));
            Assert.IsAssignableFrom<ITemporaryFailure>(error);
            Assert.Contains("IOException", error.Message);
            Assert.DoesNotContain("no confirmation", error.Message);
            var warning = Assert.Single(warnings);
            Assert.Contains("no confirmation", warning);
            Assert.DoesNotContain("response body", warning);
            var state = await engine.ActorStore.LoadOneAsync("Desk", "K", _bundle.Spec.Actors[0]);
            Assert.DoesNotContain("no confirmation", Assert.Single(state!.PendingBatches).LastError);
            Assert.Equal(5, engine.GetActorState("Desk", "K")!["last"]);
            Assert.Empty(engine.GetExternalOutputs());
            Assert.Equal(1, (await engine.RefreshOutboxStatsAsync()).PendingBatches);
        }
        var first = factory.Instance.Sends.ToArray();
        Assert.Equal(2, first.Select(s => s.Id).Distinct().Count());
        factory.Instance.Fail = false;
        clock.Now += TimeSpan.FromSeconds(5);
        await using var restarted = Engine();
        Assert.Equal(1, await restarted.RecoverPendingOutboxesAsync());
        Assert.Equal(first, factory.Instance.Sends.Skip(2));
        Assert.Single(restarted.GetExternalOutputs());
        Assert.Equal(0, (await restarted.RefreshOutboxStatsAsync()).PendingBatches);
    }

    [Fact]
    public async Task SameEnvelopeHasStableIdsPerDeployment()
    {
        var output = new ExternalOutputEvent(DateTimeOffset.UtcNow, "same-envelope", "corr", "Desk", "Done",
            new Dictionary<string, object?> { ["id"] = "K", ["n"] = 5 });
        async Task<string[]> Send(string scope)
        {
            var factory = new Factory();
            await using var host = await MessagingHost.OpenAsync(_bundle.Spec, Config.Messaging!,
                new Dictionary<string, IMessagingProviderFactory> { ["fixture"] = factory }, scope);
            await host.DeliverAsync(output, CancellationToken.None);
            return factory.Instance.Sends.Select(s => s.Id).Order().ToArray();
        }
        var ids = await Send("first");
        Assert.Equal(2, ids.Length);
        Assert.Equal(ids, await Send("first"));
        Assert.Empty(ids.Intersect(await Send("second")));
    }

    private string InstallTransport()
    {
        var root = Path.Combine(_temp.FullName, "plugins");
        var plugin = Directory.CreateDirectory(Path.Combine(root, "fixture")).FullName;
        Assert.Throws<OrgBindingsValidationException>(() => ServerPlugins.Load(Path.Combine(_temp.FullName, "missing")));
        Assert.Throws<OrgBindingsValidationException>(() => ServerPlugins.Load(root));
        File.WriteAllText(Path.Combine(plugin, "plugin.json"), """
            {"schemaVersion":2,"exports":["messaging:fixture","messaging:mapping-test"],"contractVersion":1,"id":"fixture","version":"1.0.0","entryAssembly":"AutoOrg.Tests.dll"}
            """);
        foreach (var file in new[] { "AutoOrg.Tests.dll", "AutoOrg.Tests.deps.json", "AutoOrg.Core.dll" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(plugin, file));
        return root;
    }

    [Fact]
    public async Task ApiMountOwnsBrokerConsumerAndStopsItWhenPaused()
    {
        var journal = Path.Combine(_temp.FullName, "api-journal").Replace('\\', '/');
        var bindings = Toml.Replace("[messaging.bus]", $"[messaging.bus]\njournal = '{journal}'")
            .Replace("[actors]", $"[actors]\npath = '{journal}-actors'");
        await using (var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", ClusterMode = "none", PluginDirectory = InstallTransport(),
            BindHost = "127.0.0.1", ProofPolicyOverride = ProofPolicy.DevBfs
        }))
        {
            server.App.Urls.Clear();
            server.App.Urls.Add("http://127.0.0.1:0");
            await server.App.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single() + "/v1/orgs/bridge/") };
            using var deployed = await client.PostAsJsonAsync("deploy", new { bundleJson = _bundle.ToManifestJson(), bindingsToml = bindings });
            Assert.True(deployed.IsSuccessStatusCode, await deployed.Content.ReadAsStringAsync());
            foreach (var action in new[] { "deploy", "upgrade" })
            {
                foreach (var invalid in new[] { bindings.Replace("json_dir", "in_memory"),
                             bindings.Replace("[messaging.bus]", "[messaging.bus]\ninvalid = true") })
                {
                    using var refused = await client.PostAsJsonAsync(action, new { bundleJson = _bundle.ToManifestJson(), bindingsToml = invalid });
                    Assert.Equal(422, (int)refused.StatusCode);
                }
            }
            Assert.Equal(["started"], File.ReadAllLines(journal));
            (await client.PostAsJsonAsync("pause", new { })).EnsureSuccessStatusCode();
            Assert.Equal(["started", "stopped"], File.ReadAllLines(journal));
            (await client.PostAsJsonAsync("resume", new { })).EnsureSuccessStatusCode();
            Assert.Equal(["started", "stopped", "started"], File.ReadAllLines(journal));
        }
        Assert.Equal(["started", "stopped", "started", "stopped", "closed"], File.ReadAllLines(journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplianceLoadsOnlyExplicitPluginRootAndSharesCoreContracts(bool failConsumer)
    {
        string PathOf(string name) => Path.Combine(_temp.FullName, name);
        var root = InstallTransport();
        var factory = ServerPlugins.Load(root).Messaging["fixture"];
        Assert.NotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(factory.GetType().Assembly));
        File.WriteAllText(PathOf("bundle.json"), _bundle.ToManifestJson());
        var journal = PathOf("journal");
        var bindings = failConsumer ? Toml.Replace("[inputs.source]", "[inputs.source]\nfail = true") : Toml;
        File.WriteAllText(PathOf("bindings.toml"), bindings.Replace("[messaging.bus]", $"[messaging.bus]\njournal = '{journal}'"));
        var options = AutoOrgServerOptions.ParseArgs(["--plugin-dir", root, "--bundle", PathOf("bundle.json"),
            "--bindings", PathOf("bindings.toml")]) with { ProofPolicyOverride = ProofPolicy.DevBfs, Port = GetFreePort(), BindHost = "127.0.0.1" };
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() => ApplianceHostBuilder.BuildAsync(options with { PluginDirectory = null }));
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() => ApplianceHostBuilder.BuildAsync(options with { IngressInboxOverride = "off" }));
        await using (var server = await ApplianceHostBuilder.BuildAsync(options))
        {
            if (failConsumer)
            {
                Assert.Equal(1, await server.RunUntilShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15)));
                Assert.True(server.App.Lifetime.ApplicationStopped.IsCancellationRequested);
                return;
            }
            await server.Background!.StartAsync(default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(journal) || File.ReadAllText(journal).Length == 0)
                await Task.Delay(10, timeout.Token);
            await server.Engine!.SubmitExternalAsync("corr", "Client", "Desk", "Inbound", new() { ["id"] = "K", ["n"] = 1 });
            Assert.Single(server.Engine.GetExternalOutputs());
        }
        Assert.Equal(["started", "first", "second", "stopped", "closed"], File.ReadAllLines(journal));
    }
}
