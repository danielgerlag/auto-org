using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Persistence.Cosmos;
using AutoOrg.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AutoOrg.Tests;

public sealed class CosmosPersistenceTests
{
    private const string DummyAccountKey = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";

    [Fact]
    public void ReminderIdsUseThePythonSeparatorAndDoNotAlias()
    {
        Assert.Equal(CosmosKvMemoryBackend.SanitizeId("a__b\u001fc"), CosmosReminderStore.DocId("a__b", "c"));
        Assert.NotEqual(CosmosReminderStore.DocId("a__b", "c"), CosmosReminderStore.DocId("a", "b__c"));
    }

    [Fact]
    public void BuildClient_Endpoint_UsesEntraIdAndCachesByEndpointAndClientId()
    {
        var ep = "https://autoorg-test-1.documents.azure.com:443/";
        var (client1, db1, container1, usesEntra1) = CosmosPersistence.BuildClient(
            new Dictionary<string, string> { ["endpoint"] = ep, ["database"] = "mydb" },
            "autoorg-actors");

        Assert.True(usesEntra1);
        Assert.Equal("mydb", db1);
        Assert.Equal("autoorg-actors", container1);
        Assert.Equal(new Uri(ep), client1.Endpoint);

        var (client1Again, _, _, _) = CosmosPersistence.BuildClient(
            new Dictionary<string, string> { ["endpoint"] = "https://AUTOORG-TEST-1.documents.azure.com" },
            "autoorg-threads");
        Assert.Same(client1, client1Again);

        var (clientMi1, _, _, usesEntraMi1) = CosmosPersistence.BuildClient(
            new Dictionary<string, string>
            {
                ["endpoint"] = ep,
                ["managed_identity_client_id"] = "11111111-1111-1111-1111-111111111111",
            },
            "autoorg-actors");
        Assert.True(usesEntraMi1);
        Assert.NotSame(client1, clientMi1);

        var (clientMi2, _, _, _) = CosmosPersistence.BuildClient(
            new Dictionary<string, string>
            {
                ["endpoint"] = ep,
                ["managed_identity_client_id"] = "22222222-2222-2222-2222-222222222222",
            },
            "autoorg-actors");
        Assert.NotSame(clientMi1, clientMi2);
    }

    [Fact]
    public void BuildClient_ConnectionString_PreservesKeyAuthAndDistinctCacheEntry()
    {
        var ep = "https://autoorg-test-conn.documents.azure.com:443/";
        var conn = $"AccountEndpoint={ep};AccountKey={DummyAccountKey};";

        var (connClient, db, container, usesEntraConn) = CosmosPersistence.BuildClient(
            new Dictionary<string, string> { ["connection_string"] = conn, ["container"] = "custom-c" },
            "autoorg-actors");

        Assert.False(usesEntraConn);
        Assert.Equal("autoorg", db);
        Assert.Equal("custom-c", container);
        Assert.Equal(new Uri(ep), connClient.Endpoint);

        var (entraClient, _, _, usesEntra) = CosmosPersistence.BuildClient(
            new Dictionary<string, string> { ["endpoint"] = ep },
            "autoorg-actors");

        Assert.True(usesEntra);
        Assert.NotSame(connClient, entraClient);
    }

    [Fact]
    public void BuildClient_MissingBothConnectionStringAndEndpoint_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            CosmosPersistence.BuildClient(new Dictionary<string, string>(), "autoorg-actors"));
        Assert.Contains("connection_string", ex.Message);
        Assert.Contains("endpoint", ex.Message);
    }

    [Fact]
    public void BuildClient_InvalidEndpointUri_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            CosmosPersistence.BuildClient(
                new Dictionary<string, string> { ["endpoint"] = "not-a-valid-uri" },
                "autoorg-actors"));
        Assert.Contains("endpoint", ex.Message);
    }

    [Fact]
    public void BuildClient_BothConnectionStringAndEndpoint_Throws()
    {
        var ep = "https://autoorg-both.documents.azure.com:443/";
        var ex = Assert.Throws<InvalidOperationException>(() =>
            CosmosPersistence.BuildClient(
                new Dictionary<string, string>
                {
                    ["connection_string"] = $"AccountEndpoint={ep};AccountKey={DummyAccountKey};",
                    ["endpoint"] = ep,
                },
                "autoorg-actors"));
        Assert.Contains("not both", ex.Message);
    }

    [Fact]
    public void Register_AllFiveCosmosBackends_ConstructWithEndpointWithoutControlPlaneCalls()
    {
        CosmosPersistence.Register();
        var opts = new Dictionary<string, string>
        {
            ["endpoint"] = "https://autoorg-entra-register.documents.azure.com:443/",
            ["managed_identity_client_id"] = "33333333-3333-3333-3333-333333333333",
            ["database"] = "autoorg",
        };

        var actorBinding = new ActorStoreBindingEntry("cosmos", Options: opts);
        var threadBinding = new ThreadStoreBindingEntry("cosmos", TtlHours: 24, Options: opts);
        var memBinding = new MemoryBindingEntry("cosmos_kv", Options: opts);

        var actorStore = ActorStateStoreFactory.Create(actorBinding, baseDirectory: null);
        var reminderStore = ReminderStoreFactory.Create(actorBinding, baseDirectory: null);
        var inboxStore = InboxStoreFactory.Create(actorBinding, baseDirectory: null);
        var threadStore = AgentThreadStoreFactory.Create(threadBinding, baseDirectory: null);
        var memStore = MemoryBackendFactory.Create("Notes", MemoryKind.Kv, memBinding, baseDirectory: ".");

        Assert.IsType<CosmosActorStateStore>(actorStore);
        Assert.IsType<CosmosReminderStore>(reminderStore);
        Assert.IsType<DocumentInboxStore>(inboxStore);
        Assert.IsType<CosmosAgentThreadStore>(threadStore);
        Assert.IsType<CosmosKvMemoryBackend>(memStore);
        Assert.Contains("autoorg-threads", threadStore.BackendDescription);
        Assert.Contains("autoorg-memories", memStore.BackendDescription);
    }

    [Fact]
    public void ThreadDoc_WhenTtlIsNull_OmitsTtlPropertyInJson()
    {
        var (client, db, container, _) = CosmosPersistence.BuildClient(
            new Dictionary<string, string> { ["endpoint"] = "https://autoorg-ttl-test.documents.azure.com:443/" },
            "autoorg-threads");
        var store = new CosmosAgentThreadStore(client, db, container, ttl: null, ensureCreated: false);
        using var session = JsonDocument.Parse("""{"messages":["hi"]}""");

        var doc = store.BuildThreadDoc("Support", "thread-1", session.RootElement);

        Assert.Null(doc.ttl);
        var newtonsoftJson = JsonConvert.SerializeObject(doc);
        var jObj = JObject.Parse(newtonsoftJson);
        Assert.False(jObj.ContainsKey("ttl"), $"Expected 'ttl' to be omitted when null, got: {newtonsoftJson}");

        var stjJson = System.Text.Json.JsonSerializer.Serialize(doc);
        using var stjDoc = JsonDocument.Parse(stjJson);
        Assert.False(stjDoc.RootElement.TryGetProperty("ttl", out _), $"Expected 'ttl' to be omitted in STJ when null, got: {stjJson}");
    }

    [Fact]
    public void ThreadDoc_WhenTtlIsConfigured_EmitsPositiveIntegerTtlInJson()
    {
        var (client, db, container, _) = CosmosPersistence.BuildClient(
            new Dictionary<string, string> { ["endpoint"] = "https://autoorg-ttl-test.documents.azure.com:443/" },
            "autoorg-threads");
        var store = new CosmosAgentThreadStore(client, db, container, ttl: TimeSpan.FromHours(24), ensureCreated: false);
        using var session = JsonDocument.Parse("""{"messages":["hi"]}""");

        var doc = store.BuildThreadDoc("Support", "thread-2", session.RootElement);

        Assert.Equal(86400, doc.ttl);
        var newtonsoftJson = JsonConvert.SerializeObject(doc);
        var jObj = JObject.Parse(newtonsoftJson);
        Assert.True(jObj.ContainsKey("ttl"));
        Assert.Equal(86400, jObj["ttl"]!.Value<int>());

        var stjJson = System.Text.Json.JsonSerializer.Serialize(doc);
        using var stjDoc = JsonDocument.Parse(stjJson);
        Assert.True(stjDoc.RootElement.TryGetProperty("ttl", out var ttlProp));
        Assert.Equal(86400, ttlProp.GetInt32());
    }
}
