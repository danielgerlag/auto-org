using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Persistence.Cosmos;
using Microsoft.Azure.Cosmos;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Server;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Npgsql;
using Xunit;

namespace AutoOrg.Tests;

public sealed class PersistenceProviderFactAttribute : FactAttribute
{
    public PersistenceProviderFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_PERSISTENCE") != "1")
            Skip = "Provider contracts require AUTOORG_RUN_PERSISTENCE=1 and disposable PostgreSQL/Azurite services.";
    }
}

public sealed class CosmosProviderFactAttribute : FactAttribute
{
    public CosmosProviderFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_PERSISTENCE") != "1"
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_COSMOS")))
            Skip = "Cosmos contracts require AUTOORG_RUN_PERSISTENCE=1 and AUTOORG_PERSISTENCE_COSMOS pointing at a disposable emulator.";
    }
}

public sealed class PersistenceProviderContractTests
{
    private static string Required(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Required provider configuration {name} is unavailable.");

    [PersistenceProviderFact]
    public async Task PostgresAtomicActorAcknowledgementsAndAdvisoryLocks()
    {
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var actor = "contracts_" + Guid.NewGuid().ToString("N");
        var first = new PostgresActorStateStore(connection);
        var second = new PostgresActorStateStore(connection);
        try
        {
            await PersistenceContractTests.AssertActorMutations(first, actor);
            await PersistenceContractTests.AssertCrossProcessBatchLeases(first, second, actor);
            var held = await first.AcquireDistributedLockAsync(actor, "key");
            var waiting = second.AcquireDistributedLockAsync(actor, "key");
            try
            {
                await Task.Delay(100);
                Assert.False(waiting.IsCompleted);
            }
            finally { await held.DisposeAsync(); }
            await using var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            var threads = new PostgresAgentThreadStore(connection);
            var heldThread = await threads.AcquireDistributedLockAsync(actor, "thread");
            var waitingThread = new PostgresAgentThreadStore(connection).AcquireDistributedLockAsync(actor, "thread");
            try
            {
                await Task.Delay(100);
                Assert.False(waitingThread.IsCompleted);
            }
            finally { await heldThread.DisposeAsync(); }
            await using var released = await waitingThread.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var cleanup = new NpgsqlCommand("DELETE FROM autoorg_actors WHERE actor_name=@a; DELETE FROM autoorg_outbox_claims WHERE actor_name=@a", conn);
            cleanup.Parameters.AddWithValue("a", actor); await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PersistenceProviderFact]
    public async Task ConservationPostgresIdentityUsesResolvedDestinationAndSchema()
    {
        var settings = new NpgsqlConnectionStringBuilder(Required("AUTOORG_PERSISTENCE_POSTGRES"));
        string Identity() => ConservationStores.PostgresActorStoreId(
            PostgresConnectionSource.ForConnectionString(settings.ConnectionString));
        settings.SearchPath = "public";
        var original = Identity();
        settings.ApplicationName = "conservation-test";
        Assert.Equal(original, Identity());
        _ = new PostgresActorStateStore(settings.ConnectionString);
        var tenant = "test_" + Guid.NewGuid().ToString("N");
        using var connection = new NpgsqlConnection(settings.ConnectionString);
        connection.Open();
        using (var create = new NpgsqlCommand($"CREATE SCHEMA {tenant}", connection)) create.ExecuteNonQuery();
        try
        {
            settings.SearchPath = $"{tenant}, public";
            var beforeCreation = Identity();
            Assert.NotEqual(original, beforeCreation);
            var store = new PostgresActorStateStore(settings.ConnectionString);
            Assert.Equal(beforeCreation, Identity());
            // An unrelated retired row must never reach the decoder for a fresh scope.
            using (var insert = new NpgsqlCommand($"INSERT INTO {tenant}.autoorg_actors (actor_name, actor_key, payload_json) VALUES ('old::A', 'k', '{{}}')", connection))
                await insert.ExecuteNonQueryAsync();
            var actor = new ActorDecl("A", null, [], [], []);
            Assert.Empty(await store.LoadAllAsync(new Dictionary<string, ActorDecl> { ["new::A"] = actor }));
            // Replace the physical schema without changing any connection labels.
            using var replace = new NpgsqlCommand($"DROP SCHEMA {tenant} CASCADE; CREATE SCHEMA {tenant}", connection);
            replace.ExecuteNonQuery();
            Assert.NotEqual(beforeCreation, Identity());
        }
        finally
        {
            using var drop = new NpgsqlCommand($"DROP SCHEMA {tenant} CASCADE", connection);
            drop.ExecuteNonQuery();
        }
    }

    [PersistenceProviderFact]
    public async Task ConservationInboxCacheSeparatesConnectionSettingsFromBindingOptions()
    {
        var db = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var schema = "inbox_" + Guid.NewGuid().ToString("N");
        await using var conn = new NpgsqlConnection(db);
        await conn.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", conn))
            await create.ExecuteNonQueryAsync();
        using var registry = new InMemoryOrgRegistryStore();
        try
        {
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", ClusterMode = "none", BindHost = "127.0.0.1", RegistryStoreOverride = registry,
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified, IngressInboxOverride = "on"
            });
            server.App.Urls.Clear();
            server.App.Urls.Add("http://127.0.0.1:0");
            await server.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
            var source = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "..", "examples", "Conservation", "transfer.aorg"));
            var bundleJson = OrgBundle.Build(AorgParser.Parse(source), source).ToManifestJson();
            var prefix = $"[actors]\nbackend = \"postgres\"\nconnection_string = \"{db}";
            (await http.PostAsJsonAsync("/v1/orgs/first/deploy", new
                { bundleJson, bindingsToml = prefix + $"\"\nsearchpath = \"{schema}\"" })).EnsureSuccessStatusCode();
            (await http.PostAsJsonAsync("/v1/orgs/second/deploy", new
                { bundleJson, bindingsToml = prefix + $";searchpath={schema}\"" })).EnsureSuccessStatusCode();
            var second = (await registry.GetAsync("second"))!;
            Assert.Equal("actors:postgres", second.ConservationInboxLocator);
            (await http.DeleteAsync("/v1/orgs/second")).EnsureSuccessStatusCode();
            await using var marker = new NpgsqlCommand($"SELECT retired FROM {schema}.autoorg_inbox_scopes WHERE scope=@s", conn);
            marker.Parameters.AddWithValue("s", second.InboxScope);
            Assert.Equal(true, await marker.ExecuteScalarAsync());
            await server.App.StopAsync();
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", conn);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PersistenceProviderFact]
    public async Task SharedRegistryRequiresDistributedConservationEvenWithoutRouting()
    {
        var source = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "examples", "Conservation", "transfer.aorg"));
        var bundleJson = OrgBundle.Build(AorgParser.Parse(source), source).ToManifestJson();
        var orgId = "local-" + Guid.NewGuid().ToString("N");
        using var registry = new PostgresOrgRegistryStore(Required("AUTOORG_PERSISTENCE_POSTGRES"));
        using var overrideStore = new PostgresInboxStore(Required("AUTOORG_PERSISTENCE_POSTGRES"));
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", ClusterMode = "none", BindHost = "127.0.0.1", RegistryStoreOverride = registry,
            ProofPolicyOverride = ProofPolicy.UnsafeUnverified, IngressInboxOverride = "on",
            InboxStoreOverride = overrideStore
        });
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        try
        {
            foreach (var backend in new[] { "azure_table", "cosmos", "json_dir", "in_memory" })
            {
                var bindingsToml = $"[actors]\nbackend = \"{backend}\"";
                using var response = await http.PostAsJsonAsync($"/v1/orgs/{orgId}/deploy", new { bundleJson, bindingsToml });
                Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, response.StatusCode);
                Assert.Contains("distributed turn locking", await response.Content.ReadAsStringAsync());
                Assert.Null(await registry.GetAsync(orgId));
            }
            using var localInbox = await http.PostAsJsonAsync($"/v1/orgs/{orgId}/deploy", new
            {
                bundleJson,
                bindingsToml = $"[actors]\nbackend = \"postgres\"\nconnection_string = \"{Required("AUTOORG_PERSISTENCE_POSTGRES")}\""
            });
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, localInbox.StatusCode);
            Assert.Contains("atomic scope retirement", await localInbox.Content.ReadAsStringAsync());
            Assert.Null(await registry.GetAsync(orgId));
            (await http.PostAsJsonAsync($"/v1/orgs/{orgId}/deploy", new { aorgSource = "org Ordinary" })).EnsureSuccessStatusCode();
        }
        finally
        {
            await server.App.StopAsync();
            await registry.DeleteAsync(orgId);
        }
    }

    [PersistenceProviderFact]
    public async Task PostgresReplicasApplyNonIdempotentMigrationOnce()
    {
        var scope = "upgrade_" + Guid.NewGuid().ToString("N");
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var store = new NamespacedActorStateStore(scope, new PostgresActorStateStore(connection));
        static OrgBundle Bundle(string source) => OrgBundle.Build(AorgParser.Parse(source), source,
            new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var before = Bundle("""org Swap version "1" actor Gate { state { a: Int = 1 b: Int = 2 } }""");
        var after = Bundle("""
            org Swap version "2"
              actor Gate { state { a: Int = 1 b: Int = 2 c: Int = 0 } }
              migrate from "1" { actor Gate { map a -> b map b -> a init c = 0 } }
            """);
        OrgFabricEngine Replica() => new(before, ProofPolicy.DevBfs,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        try
        {
            await using var first = Replica();
            await using var second = Replica();
            await store.CommitAsync("Gate", "k", ActorInstanceState.CreateInitial(before.Spec.Actors[0]));
            Assert.Equal(1, await first.UpgradeBundleAsync(after));
            Assert.Equal(0, await second.UpgradeBundleAsync(after));
            Assert.Equal(2, second.GetActorState("Gate", "k")!["a"]);
            var current = await store.LoadOneAsync("Gate", "k", after.Spec.Actors[0]);
            Assert.Equal(1, current!.State.Fields["b"]);
            Assert.Equal("2", current.State.ActorVersion);
        }
        finally
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var cleanup = new NpgsqlCommand("DELETE FROM autoorg_actors WHERE actor_name=@a", conn);
            cleanup.Parameters.AddWithValue("a", $"{scope}::Gate");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PersistenceProviderFact]
    public async Task RendezvousConservationRequiresCurrentSharedStoreScope()
    {
        var source = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "examples", "Conservation", "transfer.aorg"));
        var bundleJson = OrgBundle.Build(AorgParser.Parse(source), source).ToManifestJson();
        var orgId = "scope-" + Guid.NewGuid().ToString("N");
        var db = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var bindingsToml = $"[actors]\nbackend = \"postgres\"\nconnection_string = \"{db}\"";
        using var registry = new PostgresOrgRegistryStore(db);
        using var peerRegistry = new PostgresOrgRegistryStore(db);
        var ring = new List<ClusterPeer>();
        AutoOrgServerOptions Options(string peer, IOrgRegistryStore store) => new()
        {
            Mode = "api", ClusterMode = "rendezvous", BindHost = "127.0.0.1", RegistryStoreOverride = store,
            ProofPolicyOverride = ProofPolicy.UnsafeUnverified, PodIp = peer, StaticPeers = ring, IngressInboxOverride = "off"
        };
        await using var server = await ApplianceHostBuilder.BuildAsync(Options("first", registry));
        await using var peer = await ApplianceHostBuilder.BuildAsync(Options("second", peerRegistry));
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        peer.App.Urls.Clear();
        peer.App.Urls.Add("http://127.0.0.1:0");
        await server.App.StartAsync();
        await peer.App.StartAsync();
        ring.Add(new ClusterPeer("first", server.App.Urls.Single()));
        ring.Add(new ClusterPeer("second", peer.App.Urls.Single()));
        using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        using var remote = new HttpClient { BaseAddress = new Uri(peer.App.Urls.Single()) };
        (await http.PostAsJsonAsync($"/v1/orgs/{orgId}/deploy", new { bundleJson, bindingsToml })).EnsureSuccessStatusCode();
        var current = (await registry.GetAsync(orgId))!.InboxScope;
        Assert.Equal(current, (await peerRegistry.GetAsync(orgId))!.InboxScope);
        var before = await registry.GetAsync(orgId);
        Assert.Equal("actors:postgres", before!.ConservationInboxLocator);
        foreach (var route in new[] { "deploy", "upgrade" })
        {
            using var rejected = await http.PostAsJsonAsync($"/v1/orgs/{orgId}/{route}", new
            {
                bundleJson, bindingsToml = bindingsToml + "\n[shadow]\nbundle = \"missing-shadow.orgir.json\""
            });
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.Equal(before, await registry.GetAsync(orgId));
        }
        string KeyFor(string actor, string owner) => Enumerable.Range(0, 100).Select(n => $"key-{n}")
            .First(key => OrgClusterRouter.PickOwner($"{orgId}::{actor}", key, ring).PeerId == owner);
        var sender = KeyFor("Sender", "first");
        var receiver = KeyFor("Receiver", "second");
        Task<HttpResponseMessage> Forward(string? scope) => http.PostAsJsonAsync(
            $"/internal/orgs/{orgId}/deliver" + (scope is null ? "" : $"?proofScope={Uri.EscapeDataString(scope)}"),
            new { sender = "Sender", target = "Receiver", msgType = "Credit", envelopeId = "late",
                correlationId = "old", payload = new { id = "b", amount = 7 } });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Forward(OrgDeploymentRecord.NewIncarnation(orgId))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Forward(null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync($"/v1/orgs/{orgId}/state/Receiver/b")).StatusCode);
        (await remote.GetAsync($"/v1/orgs/{orgId}/state")).EnsureSuccessStatusCode();
        using var response = await http.PostAsJsonAsync($"/v1/orgs/{orgId}/ingress/Sender/Debit", new
        {
            sender = "Client", envelopeId = "debit", payload = new { id = sender, destination = receiver, amount = 7 }
        });
        response.EnsureSuccessStatusCode();
        var first = await http.GetFromJsonAsync<JsonElement>($"/v1/orgs/{orgId}/state");
        var second = await remote.GetFromJsonAsync<JsonElement>($"/v1/orgs/{orgId}/state");
        Assert.Equal(7, first.GetProperty("Sender").GetProperty(sender).GetProperty("debited").GetInt32());
        Assert.Equal(7, second.GetProperty("Receiver").GetProperty(receiver).GetProperty("credited").GetInt32());
        Assert.False(first.GetProperty("Receiver").TryGetProperty(receiver, out _));
        using var inbox = new PostgresInboxStore(db);
        await inbox.GetScopeSecretAsync(current);
        await inbox.TryAdmitAsync(InboxStoreContract.Entry(current, "pending", "lane"), new InboxLimits(10, 10));
        (await remote.DeleteAsync($"/v1/orgs/{orgId}")).EnsureSuccessStatusCode();
        Assert.Null(await registry.GetAsync(orgId));
        Assert.Null(await inbox.GetAsync(current, "pending"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => inbox.GetScopeSecretAsync(current));
        await peer.App.StopAsync();
        await server.App.StopAsync();
        await using var cleanup = new NpgsqlConnection(db);
        await cleanup.OpenAsync();
        await using (var scopeCleanup = new NpgsqlCommand("DELETE FROM autoorg_inbox_scopes WHERE scope=@scope", cleanup))
        {
            scopeCleanup.Parameters.AddWithValue("scope", current);
            await scopeCleanup.ExecuteNonQueryAsync();
        }
        await using var delete = new NpgsqlCommand("DELETE FROM autoorg_actors WHERE actor_name IN (@debit, @credit)", cleanup);
        delete.Parameters.AddWithValue("debit", current + "::Sender");
        delete.Parameters.AddWithValue("credit", current + "::Receiver");
        Assert.Equal(2, await delete.ExecuteNonQueryAsync());
    }

    [PersistenceProviderFact]
    public async Task PostgresFailingMetricListenerCannotStrandLockOrSlot()
    {
        var name = "metrics_" + Guid.NewGuid().ToString("N");
        var db = PostgresConnectionSource.ForConnectionString(new NpgsqlConnectionStringBuilder(
            Required("AUTOORG_PERSISTENCE_POSTGRES")) { ApplicationName = name }.ConnectionString);
        var store = new PostgresActorStateStore(db);
        using var listener = new MeterListener();
        var observed = new System.Collections.Concurrent.ConcurrentBag<string>();
        var active = new AsyncLocal<bool> { Value = true };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            if (!active.Value) return;
            observed.Add(instrument.Name);
            throw new InvalidOperationException("test metric fault");
        });
        foreach (var metric in new[] { OrgTelemetry.DbPoolWait, OrgTelemetry.DbLockWait, OrgTelemetry.DbLockHold })
            listener.EnableMeasurementEvents(metric);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 2; i++)
        {
            await using var handle = await store.AcquireDistributedLockAsync(name, "k", timeout.Token);
        }
        Assert.Equal(db.Budget.MaxConcurrentLocks, db.Budget.AvailableLockSlots);
        Assert.Contains("aorg.db.pool_wait", observed);
        Assert.Contains("aorg.db.lock_wait", observed);
        Assert.Contains("aorg.db.lock_hold", observed);
    }

    [PersistenceProviderFact]
    public async Task PostgresThreadRollsBackHistoryWhenProcessedWriteFails()
    {
        IAgentThreadStore store = new PostgresAgentThreadStore(Required("AUTOORG_PERSISTENCE_POSTGRES"));
        var agent = "pair_" + Guid.NewGuid().ToString("N");
        var processed = $"__agent_processed__:{agent}";
        try
        {
            await using var turn = await store.OpenTurnAsync(agent, "k");
            var old = JsonSerializer.SerializeToElement(1);
            var next = JsonSerializer.SerializeToElement(2);
            await turn.SaveWithProcessedAsync(agent, old, old, default);
            // PostgreSQL jsonb rejects a zero code point in the second write.
            await Assert.ThrowsAsync<PostgresException>(() =>
                turn.SaveWithProcessedAsync(agent, next, JsonSerializer.SerializeToElement("\0"), default));
            Assert.Equal(1, (await store.LoadAsync(agent, "k"))?.GetInt32());
            Assert.Equal(1, (await store.LoadAsync(processed, "k"))?.GetInt32());
            await turn.SaveWithProcessedAsync(agent, next, next, default);
            Assert.Equal(2, (await store.LoadAsync(agent, "k"))?.GetInt32());
            Assert.Equal(2, (await store.LoadAsync(processed, "k"))?.GetInt32());
        }
        finally
        {
            await store.DeleteAsync(agent, "k");
            await store.DeleteAsync(processed, "k");
        }
    }

    private sealed class StubMultiTurnChatClient : IChatClient
    {
        public List<List<ChatMessage>> Calls { get; } = [];
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"ack-{Calls.Count}")));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    [PersistenceProviderFact]
    public async Task PostgresThreadPreservesPolymorphicSessionAcrossTurns()
    {
        IAgentThreadStore store = new PostgresAgentThreadStore(Required("AUTOORG_PERSISTENCE_POSTGRES"));
        var agentName = "poly_" + Guid.NewGuid().ToString("N");
        const string threadKey = "t-1";
        try
        {
            var client = new StubMultiTurnChatClient();
            AIAgent agent = new ChatClientAgent(client, instructions: "Test agent.", name: agentName);

            // Turn 1
            var s1 = await agent.CreateSessionAsync();
            await agent.RunAsync("turn-1-input", s1);
            await store.SaveAsync(agentName, threadKey, await agent.SerializeSessionAsync(s1));

            // Turn 2 (loads from PostgreSQL JSONB)
            var loaded1 = await store.LoadAsync(agentName, threadKey);
            Assert.NotNull(loaded1);
            var s2 = await agent.DeserializeSessionAsync(loaded1!.Value);
            await agent.RunAsync("turn-2-input", s2);
            await store.SaveAsync(agentName, threadKey, await agent.SerializeSessionAsync(s2));

            // Turn 3
            var loaded2 = await store.LoadAsync(agentName, threadKey);
            Assert.NotNull(loaded2);
            var s3 = await agent.DeserializeSessionAsync(loaded2!.Value);
            await agent.RunAsync("turn-3-input", s3);

            var turn3Texts = client.Calls[^1].Select(m => m.Text).ToList();
            Assert.Contains("turn-1-input", turn3Texts);
            Assert.Contains("turn-2-input", turn3Texts);
            Assert.Contains("turn-3-input", turn3Texts);
        }
        finally
        {
            await store.DeleteAsync(agentName, threadKey);
        }
    }

    [PersistenceProviderFact]
    public async Task PostgresLostTurnCannotOverwriteSuccessorStateOutboxOrThread()
    {
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var scope = "turn_" + Guid.NewGuid().ToString("N");
        var isolated = new NpgsqlConnectionStringBuilder(connection) { ApplicationName = scope }.ConnectionString;
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        async Task DisconnectHolder()
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                WHERE application_name = @scope AND pid IN
                    (SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND granted)
                """, admin);
            cmd.Parameters.AddWithValue("scope", scope);
            Assert.Equal(true, await cmd.ExecuteScalarAsync());
        }

        try
        {
            IActorStateStore actors = new NamespacedActorStateStore(scope, new PostgresActorStateStore(isolated));
            await using var stale = await actors.OpenTurnAsync("Counter", "k");
            await stale.CommitAsync(PersistenceContractTests.State(1));
            await DisconnectHolder();
            await using (var owner = await actors.OpenTurnAsync("Counter", "k"))
                await owner.CommitAsync(PersistenceContractTests.State(2), PersistenceContractTests.Batch("winner"));
            await Assert.ThrowsAnyAsync<NpgsqlException>(() =>
                stale.CommitAsync(PersistenceContractTests.State(3), PersistenceContractTests.Batch("lost")));
            var current = await actors.LoadOneAsync("Counter", "k", PersistenceContractTests.Actor);
            Assert.Equal(2, current!.State.Fields["count"]);
            Assert.Equal("winner", Assert.Single(current.PendingBatches).InputEnvelopeId);

            IAgentThreadStore threads = new PostgresAgentThreadStore(isolated);
            var processed = $"__agent_processed__:{scope}";
            await using var old = await threads.OpenTurnAsync(scope, "k");
            await DisconnectHolder();
            await using (var owner = await threads.OpenTurnAsync(scope, "k"))
            {
                await owner.SaveAsync(scope, JsonSerializer.SerializeToElement(2), default);
                await owner.SaveAsync(processed, JsonSerializer.SerializeToElement(2), default);
            }
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => old.SaveAsync(scope, JsonSerializer.SerializeToElement(3), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.SaveAsync(processed, JsonSerializer.SerializeToElement(3), default));
            Assert.Equal(2, (await threads.LoadAsync(scope, "k"))?.GetInt32());
            Assert.Equal(2, (await threads.LoadAsync(processed, "k"))?.GetInt32());
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand("""
                DELETE FROM autoorg_actors WHERE actor_name = @scope || '::Counter';
                DELETE FROM autoorg_threads WHERE agent_name IN (@scope, '__agent_processed__:' || @scope)
                """, admin);
            cleanup.Parameters.AddWithValue("scope", scope);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PersistenceProviderFact]
    public async Task PostgresOrgRegistryAssignsIncarnations_AndKeepsLegacyRecordsOnTheirOrgId()
    {
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var orgId = "inc-" + Guid.NewGuid().ToString("N")[..12];
        using var registry = new PostgresOrgRegistryStore(connection);
        try
        {
            await IngressInboxTests.AssertIncarnations(registry, orgId);

            await using (var conn = new NpgsqlConnection(connection))
            {
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand("UPDATE autoorg_orgs SET incarnation = NULL WHERE org_id = @id", conn);
                cmd.Parameters.AddWithValue("id", orgId);
                await cmd.ExecuteNonQueryAsync();
            }
            var legacy = (await registry.GetAsync(orgId))!;
            Assert.Equal((orgId, (string?)null), (legacy.InboxScope, legacy.Incarnation));
            Assert.Null((await registry.SaveAsync(legacy with { Status = "paused" }, "pause")).Incarnation);
            Assert.Equal(orgId, (await registry.GetAsync(orgId))!.InboxScope);
        }
        finally { await registry.DeleteAsync(orgId); }
    }

    [PersistenceProviderFact]
    public async Task PostgresReminderStoreLeasesUntilComplete_AndRedeliversAfterCrash()
    {
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var actor = "ReminderContract_" + Guid.NewGuid().ToString("N");
        using var replicaA = new PostgresReminderStore(connection) { LeaseDuration = TimeSpan.FromMilliseconds(600) };
        using var replicaB = new PostgresReminderStore(connection) { LeaseDuration = TimeSpan.FromMilliseconds(600) };
        try
        {
            await replicaA.ScheduleAsync(actor, "k1", "once", "corr-1", TimeSpan.Zero);
            await replicaA.ScheduleAsync(actor, "k1", "tick", "corr-1", TimeSpan.Zero, TimeSpan.FromMilliseconds(400));

            // Crash between claim and dispatch: replica A claims and dies without calling CompleteAsync.
            var first = (await replicaA.ClaimDueAsync(actor)).OrderBy(t => t.ReminderName, StringComparer.Ordinal).ToList();
            Assert.Equal([("once", 1L), ("tick", 1L)], first.Select(t => (t.ReminderName, t.TickSeq)).ToList());
            Assert.Empty(await replicaB.ClaimDueAsync(actor));
            Assert.Equal(2, (await replicaB.ListActiveAsync(actor)).Count);

            // After lease expiry, replica B recovers the exact same TickSeq and ScheduleId.
            await Task.Delay(750);
            var recovered = (await replicaB.ClaimDueAsync(actor)).OrderBy(t => t.ReminderName, StringComparer.Ordinal).ToList();
            Assert.Equal(
                first.Select(t => (t.ReminderName, t.TickSeq, t.ScheduleId)).ToList(),
                recovered.Select(t => (t.ReminderName, t.TickSeq, t.ScheduleId)).ToList());

            foreach (var tick in recovered)
                await replicaB.CompleteAsync(tick);
            // Stale completion from crashed replica A is a fenced no-op.
            foreach (var stale in first)
                await replicaA.CompleteAsync(stale);

            var active = await replicaB.ListActiveAsync(actor);
            var remaining = Assert.Single(active);
            Assert.Equal(("tick", 1L), (remaining.ReminderName, remaining.TickSeq));

            await Task.Delay(500);
            var next = await replicaB.ClaimDueAsync(actor);
            var secondTick = Assert.Single(next);
            Assert.Equal(("tick", 2L), (secondTick.ReminderName, secondTick.TickSeq));
            await replicaB.CompleteAsync(secondTick);
        }
        finally
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var cleanup = new NpgsqlCommand("DELETE FROM autoorg_reminders WHERE actor_name = @a", conn);
            cleanup.Parameters.AddWithValue("a", actor);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PersistenceProviderFact]
    public async Task PostgresConservationRetirementFencesAnInFlightAndACachedReplicaAdmission()
    {
        var db = Required("AUTOORG_PERSISTENCE_POSTGRES");
        const string orgId = "ledger";
        var scope = OrgDeploymentRecord.NewIncarnation(orgId);
        using var writer = new PostgresInboxStore(db);
        using var retiring = new PostgresInboxStore(db);
        var stale = new NamespacedInboxStore(orgId, writer, scope, retireOnDelete: true);
        var owner = new NamespacedInboxStore(orgId, retiring, scope, retireOnDelete: true);
        var limits = new InboxLimits(10, 10, ExactDepth: true);
        await using var conn = new NpgsqlConnection(db);
        await conn.OpenAsync();
        try
        {
            var output = new InboxOutput("early", "corr", "sender", "notice", new Dictionary<string, object?>(), DateTimeOffset.UtcNow);
            await stale.AppendOutputAsync(orgId, output);
            Assert.Single(await owner.ListOutputsAsync(orgId, "corr", DateTimeOffset.UnixEpoch));
            await stale.GetScopeSecretAsync(orgId);
            await using var tx = await conn.BeginTransactionAsync();
            // Hold admission at the quota check, after it has locked the active scope but before it writes.
            await using var quota = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtext('autoorg:inbox_quota:' || @s))", conn, tx);
            quota.Parameters.AddWithValue("s", scope);
            await quota.ExecuteNonQueryAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            async Task<int> WaitingOn(int blocker)
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT pid FROM pg_locks WHERE NOT granted AND @blocker = ANY(pg_blocking_pids(pid)) LIMIT 1", conn, tx);
                cmd.Parameters.AddWithValue("blocker", blocker);
                while (true)
                {
                    if (await cmd.ExecuteScalarAsync(timeout.Token) is int pid) return pid;
                    await Task.Delay(10, timeout.Token);
                }
            }
            var admit = stale.TryAdmitAsync(InboxStoreContract.Entry(orgId, "first", "A"), limits, timeout.Token);
            int admitting = await WaitingOn(conn.ProcessID);
            var purge = owner.DeleteScopeAsync(orgId, timeout.Token);
            await WaitingOn(admitting);
            await tx.CommitAsync();
            Assert.Equal(InboxAdmitDecision.Admitted, (await admit).Decision);
            Assert.Equal(1, await purge);
            Assert.Null(await stale.GetAsync(orgId, "first"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                stale.TryAdmitAsync(InboxStoreContract.Entry(orgId, "late", "B"), limits));
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale.GetScopeSecretAsync(orgId));
            Assert.Null(await stale.GetAsync(orgId, "late"));
            await stale.AppendOutputAsync(orgId, output with { EnvelopeId = "late" });
            Assert.Empty(await owner.ListOutputsAsync(orgId, "corr", DateTimeOffset.UnixEpoch));
            Assert.Equal(0, await owner.DeleteScopeAsync(orgId));
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand("""
                DELETE FROM autoorg_inbox_entries WHERE scope=@s;
                DELETE FROM autoorg_inbox_lanes WHERE scope=@s;
                DELETE FROM autoorg_inbox_outputs WHERE scope=@s;
                DELETE FROM autoorg_inbox_scopes WHERE scope=@s;
                """, conn);
            cleanup.Parameters.AddWithValue("s", scope);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PersistenceProviderFact]
    public async Task PostgresInboxStorePassesTheInboxContractAcrossReplicas()
    {
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var scope = "contracts_" + Guid.NewGuid().ToString("N");
        using var replicaA = new PostgresInboxStore(connection);
        using var replicaB = new PostgresInboxStore(connection);
        try
        {
            await InboxStoreContract.AssertAll(replicaA, replicaB, scope);

            var woken = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await replicaB.StartWakeupListenerAsync(s => { if (s == scope + "-wake") woken.TrySetResult(s); });
            await Task.Delay(500);
            await replicaA.TryAdmitAsync(InboxStoreContract.Entry(scope + "-wake", "w1", "W"), new InboxLimits(10, 10));
            Assert.Equal(scope + "-wake", await woken.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var cleanup = new NpgsqlCommand("""
                DELETE FROM autoorg_inbox_entries WHERE scope LIKE @s;
                DELETE FROM autoorg_inbox_lanes WHERE scope LIKE @s;
                DELETE FROM autoorg_inbox_outputs WHERE scope LIKE @s;
                DELETE FROM autoorg_inbox_scopes WHERE scope LIKE @s;
                """, conn);
            cleanup.Parameters.AddWithValue("s", scope + "%");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PersistenceProviderFact]
    public void PostgresRoleTaskSignatureLedgerIsSharedAndExpires()
    {
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var scope = "contracts_" + Guid.NewGuid().ToString("N");
        var db = PostgresConnectionSource.ForConnectionString(connection);
        var replicaA = new PostgresRoleTaskSignatureLedger(db, scope);
        var replicaB = new PostgresRoleTaskSignatureLedger(db, scope);
        var otherOrg = new PostgresRoleTaskSignatureLedger(db, scope + "_other");
        var now = DateTimeOffset.UtcNow;
        try
        {
            Assert.True(replicaA.TryRecord("sig", "gate-1", now.AddMinutes(5), now));
            Assert.False(replicaB.TryRecord("sig", "gate-2", now.AddMinutes(5), now));
            Assert.True(replicaB.TryRecord("sig", "gate-1", now.AddMinutes(5), now));
            Assert.True(replicaB.Contains("sig", now));
            Assert.True(otherOrg.TryRecord("sig", "gate-2", now.AddMinutes(5), now));

            Assert.True(replicaA.TryRecord("expired", "gate-1", now.AddSeconds(-1), now));
            Assert.False(replicaB.Contains("expired", now));
            Assert.True(replicaB.TryRecord("expired", "gate-2", now.AddMinutes(5), now));
        }
        finally
        {
            using var conn = new NpgsqlConnection(connection);
            conn.Open();
            using var cleanup = new NpgsqlCommand("DELETE FROM autoorg_consumed_role_task_signatures WHERE scope LIKE @s", conn);
            cleanup.Parameters.AddWithValue("s", scope + "%"); cleanup.ExecuteNonQuery();
        }
    }

    [PersistenceProviderFact]
    public void PostgresMemoryQueriesQuarantineAndEmbeddingFailures()
    {
        var connection = Required("AUTOORG_PERSISTENCE_POSTGRES");
        var name = "contracts_" + Guid.NewGuid().ToString("N");
        var kv = new PostgresKvMemoryBackend(name, MemoryKind.Kv, connection);
        var log = new PostgresHashLogMemoryBackend(name, connection);
        var vectors = new PostgresPgVectorMemoryBackend(name, connection, dimensions: 8);
        try
        {
            kv.WriteOrAppend("key", "old", "author");
            kv.WriteOrAppend("key", "new", "author");
            kv.WriteOrAppend("other", "key key key", "author");
            Assert.Equal(2, kv.ReadAll().Count);
            Assert.Equal("key=new", Assert.Single(kv.Query("key", 1)));
            Assert.Empty(kv.Query("key", 0));
            Assert.Single(kv.Query("", 1));
            kv.Propose("first", "author"); kv.Propose("second", "author");
            Assert.Throws<IOException>(() => kv.CurateStaged(e => e == "second" ? throw new IOException("filter failed") : true));
            Assert.Single(kv.PeekStaged());
            Assert.Equal(0, kv.CurateStaged(_ => false));
            log.WriteOrAppend(null, "one", "author");
            log.WriteOrAppend(null, "two", "author");
            log.WriteOrAppend(null, "three", "author");
            Assert.Throws<InvalidOperationException>(() => log.Propose("unauthorized proposal", "author"));
            Assert.Equal(["two", "three"], log.Query("one", 2));
            Assert.True(log.VerifyHashChain());
            Assert.Empty(log.Query("", -1));

            vectors.WriteOrAppend(null, "alpha_token", "author");
            vectors.WriteOrAppend(null, "different subject", "author");
            Assert.Equal("alpha_token", vectors.Query("ALPHA_TOKEN", 1)[0]);
            Assert.Empty(vectors.Query("alpha", -1));
            var failing = new PostgresPgVectorMemoryBackend(name, connection, (_, _) => throw new IOException("provider failed"), "deployment", 8);
            failing.Propose("pending vector", "author");
            Assert.Throws<IOException>(() => failing.CurateStaged());
            Assert.Single(failing.PeekStaged());
            Assert.Equal(2, failing.ReadAll().Count);
            foreach (var invalid in new float[]?[] { null, [], [1, 0], [float.NaN, 0, 0, 0, 0, 0, 0, 0] })
            {
                var invalidBackend = new PostgresPgVectorMemoryBackend(name, connection, (_, _) => invalid, "deployment", 8);
                Assert.Throws<InvalidOperationException>(() => invalidBackend.WriteOrAppend(null, "invalid vector", "author"));
            }
            Assert.Equal(1, vectors.CurateStaged());
            Assert.Empty(vectors.PeekStaged());
        }
        finally
        {
            using var conn = new NpgsqlConnection(connection);
            conn.Open();
            using var cleanup = new NpgsqlCommand("""
                DELETE FROM autoorg_memory_kv WHERE store_name=@s;
                DELETE FROM autoorg_memory_vectors WHERE store_name=@s;
                DELETE FROM autoorg_memory_staged WHERE store_name=@s;
                DELETE FROM autoorg_audit_log WHERE store_name=@s;
                """, conn);
            cleanup.Parameters.AddWithValue("s", name); cleanup.ExecuteNonQuery();
        }
    }

    [PersistenceProviderFact]
    public async Task AzureTableRemindersLeaseUntilDispatchCompletes()
    {
        var connection = Required("AUTOORG_PERSISTENCE_AZURE");
        var tableName = "Reminders" + Guid.NewGuid().ToString("N");
        var a = new AzureTableReminderStore(connection, tableName);
        try
        {
            await ReminderLeaseContract(a, new AzureTableReminderStore(connection, tableName), async () =>
            {
                var table = new TableClient(connection, tableName);
                await foreach (var e in table.QueryAsync<TableEntity>())
                {
                    e["NextDueEpochMs"] = 1L;
                    await table.UpdateEntityAsync(e, e.ETag, TableUpdateMode.Replace);
                }
            });
        }
        finally { await new TableServiceClient(connection).DeleteTableAsync(tableName); }
    }

    internal static async Task ReminderLeaseContract(IReminderStore a, IReminderStore b, Func<Task> expire)
    {
        await a.ScheduleAsync("Actor", "key", "once", "corr", TimeSpan.Zero);
        await a.ScheduleAsync("Actor", "key", "repeat", "corr", TimeSpan.Zero, TimeSpan.FromHours(1));
        Assert.NotNull(await b.PeekNextDueAsync());
        var first = (await a.ClaimDueAsync()).OrderBy(t => t.ReminderName).ToArray();
        Assert.Equal(new[] { "once", "repeat" }, first.Select(t => t.ReminderName));
        Assert.Empty(await b.ClaimDueAsync());
        Assert.All(await b.ListActiveAsync(), info => Assert.Equal(0L, info.TickSeq));

        await expire();
        var recovered = (await b.ClaimDueAsync()).OrderBy(t => t.ReminderName).ToArray();
        Assert.Equal(first.Select(t => (t.ScheduleId, t.TickSeq)), recovered.Select(t => (t.ScheduleId, t.TickSeq)));
        foreach (var tick in recovered)
            await b.CompleteAsync(tick);
        var repeat = Assert.Single(await a.ListActiveAsync());
        Assert.Equal(("repeat", 1L, recovered[1].ClaimedAt.AddHours(1)), (repeat.ReminderName, repeat.TickSeq, repeat.NextDueAt));

        await a.ScheduleAsync("Actor", "key", "once", "old", TimeSpan.Zero);
        var stale = Assert.Single(await a.ClaimDueAsync());
        await b.ScheduleAsync("Actor", "key", "once", "new", TimeSpan.Zero);
        await a.CompleteAsync(stale);
        var replacement = Assert.Single(await b.ClaimDueAsync());
        Assert.Equal("new", replacement.CorrelationId);
        Assert.NotEqual(stale.ScheduleId, replacement.ScheduleId);
    }

    [PersistenceProviderFact]
    public async Task AzureTableInboxStorePassesTheInboxContractAcrossReplicas()
    {
        var connection = Required("AUTOORG_PERSISTENCE_AZURE");
        var table = "Inbox" + Guid.NewGuid().ToString("N");
        try
        {
            await DocumentInboxContract(() => new AzureTableInboxDocumentStore(connection, table), "contracts");
        }
        finally { await new TableServiceClient(connection).DeleteTableAsync(table); }
    }

    [PersistenceProviderFact]
    public async Task AzureTableThreadStoreKeepsDocumentsLargerThanOneProperty()
    {
        var connection = Required("AUTOORG_PERSISTENCE_AZURE");
        var table = "Threads" + Guid.NewGuid().ToString("N");
        IAgentThreadStore store = new AzureTableAgentThreadStore(connection, table);
        try
        {
            var large = string.Concat(Enumerable.Repeat("a\U0001F600", 20_000));
            await store.SaveAsync("Agent", "k", JsonSerializer.SerializeToElement(large));
            Assert.Equal(large, (await store.LoadAsync("Agent", "k"))?.GetString());
            await store.SaveAsync("Agent", "k", JsonSerializer.SerializeToElement("short"));
            Assert.Equal("short", (await store.LoadAsync("Agent", "k"))?.GetString());
        }
        finally { await new TableServiceClient(connection).DeleteTableAsync(table); }
    }

    /// <summary>The shared inbox contract across two replicas plus payloads at the 1 MiB ingress cap.</summary>
    internal static async Task DocumentInboxContract(Func<IInboxDocumentStore> makeDocs, string scope)
    {
        var a = new DocumentInboxStore(makeDocs());
        var b = new DocumentInboxStore(makeDocs());
        await InboxStoreContract.AssertAll(a, b, scope);
        await AssertLargePayloads(a, b, scope + "-big");
    }

    /// <summary>Payloads at the 1 MiB ingress cap, ASCII and CJK/HTML/emoji text, admit, drain, and round-trip.</summary>
    internal static async Task AssertLargePayloads(DocumentInboxStore a, DocumentInboxStore b, string scope)
    {
        const int cap = 1024 * 1024;
        const string unit = "東京<&>'+\"\\😀";
        var texts = new Dictionary<string, string>
        {
            ["ascii"] = new string('x', cap - 32),
            ["mixed"] = string.Concat(Enumerable.Repeat(unit, (cap - 32) / 19))
        };
        var limits = new InboxLimits(10, 10);
        foreach (var (id, text) in texts)
        {
            var bodyBytes = 11 + Encoding.UTF8.GetByteCount(text) + text.Count(ch => ch is '"' or '\\');
            Assert.True(bodyBytes <= cap, $"{id} body is {bodyBytes} bytes");
            var e = InboxStoreContract.Entry(scope, id, "L");
            e = e with { Envelope = e.Envelope with { Payload = new Dictionary<string, object?> { ["text"] = text, ["n"] = 1 } } };
            Assert.Equal(InboxAdmitDecision.Admitted, (await a.TryAdmitAsync(e, limits)).Decision);
            Assert.Equal(InboxAdmitDecision.Duplicate, (await b.TryAdmitAsync(e, limits)).Decision);
            Assert.Equal(text, (await b.GetAsync(scope, id))!.Envelope.Payload["text"]);
        }
        Assert.Equal(texts.Values, (await b.ListAsync(scope, null, null, 10)).Entries.Select(x => (string)x.Envelope.Payload["text"]!));
        foreach (var (id, text) in texts)
        {
            var claim = Assert.Single(await b.ClaimLaneHeadsAsync(scope, "drain", 1, TimeSpan.FromMinutes(1)));
            Assert.Equal((id, text), (claim.Entry.EnvelopeId, (string)claim.Entry.Envelope.Payload["text"]!));
            Assert.True(await b.TransitionAsync(claim, new InboxTransition.Complete(InboxOutcome.Committed, "p", TimeSpan.FromHours(1))));
            var done = (await a.GetAsync(scope, id))!;
            Assert.Equal((InboxStatus.Completed, text, 1), (done.Status, (string)done.Envelope.Payload["text"]!, done.Envelope.Payload["n"]));
        }
        foreach (var (id, text) in texts)
        {
            // An echo of the body: the output document must hold it too.
            await a.AppendOutputAsync(scope, new InboxOutput($"out-{id}", $"corr-{id}", "Echo", "Echoed",
                new Dictionary<string, object?> { ["text"] = text, ["n"] = 1 }, DateTimeOffset.UtcNow, id));
            var output = Assert.Single(await b.ListOutputsAsync(scope, $"corr-{id}", DateTimeOffset.MinValue));
            Assert.Equal((text, 1, id), ((string)output.Payload["text"]!, output.Payload["n"], output.RootEnvelopeId));
        }
        Assert.True(await a.DeleteAsync(scope, "ascii"));
        Assert.Null(await b.GetAsync(scope, "ascii"));
        Assert.Equal(0, await b.DeleteScopeAsync(scope));
        Assert.Null(await a.GetAsync(scope, "mixed"));
    }

    [PersistenceProviderFact]
    public async Task AzureTableConditionalActorAcknowledgementsAndKvIsolation()
    {
        var connection = Required("AUTOORG_PERSISTENCE_AZURE");
        var table = "Contracts" + Guid.NewGuid().ToString("N");
        try
        {
            var actorStore = new AzureTableActorStateStore(connection, table);
            await PersistenceContractTests.AssertActorMutations(actorStore);
            await PersistenceContractTests.AssertCrossProcessBatchLeases(actorStore, new AzureTableActorStateStore(connection, table), "Leases");
            var kv = new AzureTableMemoryBackend("a/b", MemoryKind.Kv, connection, table);
            var other = new AzureTableMemoryBackend("a_b", MemoryKind.Kv, connection, table);
            kv.WriteOrAppend("key", "old", "author");
            kv.WriteOrAppend("key", "new", "author");
            Assert.Contains("new", Assert.Single(kv.Query("key", 1)));
            Assert.Single(kv.ReadAll());
            Assert.Empty(other.ReadAll());
            kv.Propose("first", "author"); kv.Propose("second", "author");
            var pending = kv.PeekStaged();
            Assert.Equal(2, pending.Count);
            Assert.Throws<IOException>(() => kv.CurateStaged(e => e == pending[1].Entry ? throw new IOException("filter failed") : true));
            Assert.Equal(pending[1], Assert.Single(kv.PeekStaged()));
            Assert.Contains(kv.ReadAll(), entry => entry.EndsWith("=" + pending[0].Entry, StringComparison.Ordinal));
            Assert.Equal(2, kv.ReadAll().Count);
            Assert.Equal(0, other.CurateStaged());
            Assert.Equal(pending[1], Assert.Single(kv.PeekStaged()));
            Assert.Empty(kv.Query("key", 0));
        }
        finally { await new TableClient(connection, table).DeleteAsync(); }
    }

    [PersistenceProviderFact]
    public void AzureBlobNamespacesAndDeleteGapRetryDoNotDuplicatePromotion()
    {
        var connection = Required("AUTOORG_PERSISTENCE_AZURE");
        var containerName = "contracts-" + Guid.NewGuid().ToString("N");
        var container = new BlobContainerClient(connection, containerName);
        try
        {
            var first = new AzureBlobMemoryBackend("a/b", MemoryKind.Kv, connection, containerName);
            var second = new AzureBlobMemoryBackend("a_b", MemoryKind.Kv, connection, containerName);
            first.WriteOrAppend("key", "first", "author");
            second.WriteOrAppend("key", "second", "author");
            Assert.Equal("key=first", Assert.Single(first.ReadAll()));
            Assert.Equal("key=second", Assert.Single(second.ReadAll()));
            first.Propose("proposal", "author");
            second.ClearStaged();
            Assert.Single(first.PeekStaged());
            Assert.Empty(second.PeekStaged());
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("a/b"))).ToLowerInvariant();
            var stagedBlob = Assert.Single(container.GetBlobs(Azure.Storage.Blobs.Models.BlobTraits.None,
                Azure.Storage.Blobs.Models.BlobStates.None, prefix: $"stores/{digest}/staged/", cancellationToken: default));
            var lease = container.GetBlobClient(stagedBlob.Name).GetBlobLeaseClient();
            lease.Acquire(TimeSpan.FromSeconds(15));
            try
            {
                Assert.Throws<RequestFailedException>(() => first.CurateStaged());
                Assert.Single(first.PeekStaged());
                Assert.Equal(2, first.ReadAll().Count);
            }
            finally { lease.Release(); }
            Assert.Equal(1, first.CurateStaged());
            Assert.Equal(2, first.ReadAll().Count);
            Assert.Empty(first.PeekStaged());
            Assert.Equal("key=first", Assert.Single(first.Query("key", 1)));
            Assert.Empty(first.Query("", 0));
            Assert.Single(first.Query("", 1));
        }
        finally { container.DeleteIfExists(); }
    }

    [PersistenceProviderFact]
    public void AzureAuthenticationErrorsAreNotTreatedAsMissingResources()
    {
        var connection = Required("AUTOORG_PERSISTENCE_AZURE");
        var bad = Regex.Replace(connection, "AccountKey=[^;]+", "AccountKey=" + Convert.ToBase64String(new byte[64]));
        Assert.NotEqual(connection, bad);
        var blobError = Assert.Throws<RequestFailedException>(() => new AzureBlobMemoryBackend("bad", MemoryKind.Kv, bad, "must-not-create"));
        Assert.Equal(403, blobError.Status);
        var tableError = Assert.Throws<RequestFailedException>(() => new AzureTableActorStateStore(bad, "MustNotCreate"));
        Assert.Equal(403, tableError.Status);
    }
}

// Opt-in: CI does not provision a Cosmos emulator, so this stays outside the required
// PersistenceProviderContractTests set that scripts/verify_persistence.py demands all execute.
public sealed class CosmosProviderContractTests
{
    [CosmosProviderFact]
    public async Task CosmosRemindersLeaseUntilDispatchCompletesAndDoNotAlias()
    {
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_COSMOS")!;
        using var client = new CosmosClient(connection, new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true });
        const string database = "autoorg";
        var containerName = "reminders-" + Guid.NewGuid().ToString("N");
        var a = new CosmosReminderStore(client, database, containerName);
        var container = client.GetContainer(database, containerName);
        var pk = new PartitionKey("Actor");
        try
        {
            await PersistenceProviderContractTests.ReminderLeaseContract(a, new CosmosReminderStore(client, database, containerName), async () =>
            {
                foreach (var name in new[] { "once", "repeat" })
                    await container.PatchItemAsync<object>(CosmosReminderStore.DocId("key", name), pk,
                        [PatchOperation.Set("/nextDueEpochMs", 1L)]);
            });

            await a.ScheduleAsync("Actor", "a__b", "c", "first", TimeSpan.FromHours(1));
            await a.ScheduleAsync("Actor", "a", "b__c", "second", TimeSpan.FromHours(1));
            await a.CancelAsync("Actor", "a", "b__c");
            var missing = await Assert.ThrowsAsync<CosmosException>(() =>
                container.ReadItemAsync<object>(CosmosReminderStore.DocId("a", "b__c"), pk));
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK,
                (await container.ReadItemAsync<object>(CosmosReminderStore.DocId("a__b", "c"), pk)).StatusCode);
        }
        finally { await container.DeleteContainerAsync(); }
    }

    [CosmosProviderFact]
    public async Task CosmosConditionalActorAcknowledgementsAndBatchLeases()
    {
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_COSMOS")!;
        using var client = new CosmosClient(connection, new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true });
        const string database = "autoorg";
        var container = "contracts-" + Guid.NewGuid().ToString("N");
        try
        {
            var store = new CosmosActorStateStore(client, database, container);
            await PersistenceContractTests.AssertActorMutations(store);
            await PersistenceContractTests.AssertCrossProcessBatchLeases(store, new CosmosActorStateStore(client, database, container), "Leases");
        }
        finally { await client.GetDatabase(database).GetContainer(container).DeleteContainerAsync(); }
    }

    [CosmosProviderFact]
    public async Task CosmosInboxStorePassesTheInboxContractAcrossReplicas()
    {
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_COSMOS")!;
        using var client = new CosmosClient(connection, new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true });
        const string database = "autoorg";
        var container = "inbox-" + Guid.NewGuid().ToString("N");
        try
        {
            await PersistenceProviderContractTests.DocumentInboxContract(() => new CosmosInboxDocumentStore(client, database, container), "contracts");
        }
        finally { await client.GetDatabase(database).GetContainer(container).DeleteContainerAsync(); }
    }
}
