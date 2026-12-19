using System.Net;
using System.Net.Http;
using AutoOrg.Core;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Runtime;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Xunit;

namespace AutoOrg.Tests;

public sealed class AzureStorageAuthTests
{
    private sealed class StubTokenCredential(string token = "test-entra-token") : TokenCredential
    {
        public int Calls { get; private set; }
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new(GetToken(requestContext, cancellationToken));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var resp = new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
            resp.Headers.Add("x-ms-request-id", Guid.NewGuid().ToString("N"));
            return resp;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }

    [Fact]
    public void ResolveTableEndpoint_PrecedenceAndDerivation()
    {
        var all = new Dictionary<string, string>
        {
            ["table_endpoint"] = "https://specific.table.core.windows.net",
            ["account_url"] = "https://generic.table.core.windows.net",
            ["account_name"] = "myacct"
        };
        Assert.Equal(new Uri("https://specific.table.core.windows.net"), AzureStorageClientFactory.ResolveTableEndpoint(all, "actors.azure_table"));

        var accountUrlOnly = new Dictionary<string, string>
        {
            ["account_url"] = "https://generic.table.core.windows.net",
            ["account_name"] = "myacct"
        };
        Assert.Equal(new Uri("https://generic.table.core.windows.net"), AzureStorageClientFactory.ResolveTableEndpoint(accountUrlOnly, "actors.azure_table"));

        var accountNameOnly = new Dictionary<string, string>
        {
            ["account_name"] = "  MyStorageAcct01  "
        };
        Assert.Equal(new Uri("https://mystorageacct01.table.core.windows.net"), AzureStorageClientFactory.ResolveTableEndpoint(accountNameOnly, "actors.azure_table"));
    }

    [Fact]
    public void ResolveBlobEndpoint_PrecedenceAndDerivation()
    {
        var all = new Dictionary<string, string>
        {
            ["blob_endpoint"] = "https://specific.blob.core.windows.net",
            ["account_url"] = "https://generic.blob.core.windows.net",
            ["account_name"] = "myacct"
        };
        Assert.Equal(new Uri("https://specific.blob.core.windows.net"), AzureStorageClientFactory.ResolveBlobEndpoint(all, "files.azure_blob"));

        var accountNameOnly = new Dictionary<string, string> { ["account_name"] = "mystorageacct02" };
        Assert.Equal(new Uri("https://mystorageacct02.blob.core.windows.net"), AzureStorageClientFactory.ResolveBlobEndpoint(accountNameOnly, "files.azure_blob"));
    }

    [Theory]
    [InlineData("table_endpoint", "not-a-uri")]
    [InlineData("table_endpoint", "ftp://example.com")]
    [InlineData("account_url", "/relative/path")]
    [InlineData("account_name", "ab")]
    [InlineData("account_name", "bad-name-with-hyphen")]
    [InlineData("account_name", "evil.com#")]
    public void ResolveTableEndpoint_RejectsInvalidValues(string key, string value)
    {
        var opts = new Dictionary<string, string> { [key] = value };
        Assert.Throws<InvalidOperationException>(() => AzureStorageClientFactory.ResolveTableEndpoint(opts, "actors.azure_table"));
    }

    [Fact]
    public void CreateServiceClients_SupportsConnectionStringAndEntraId()
    {
        var tableFromConn = AzureStorageClientFactory.CreateTableServiceClient(
            new Dictionary<string, string> { ["connection_string"] = "UseDevelopmentStorage=true" },
            "actors.azure_table");
        Assert.Contains("127.0.0.1", tableFromConn.Uri.Host);

        var blobFromConn = AzureStorageClientFactory.CreateBlobServiceClient(
            new Dictionary<string, string> { ["connection_string"] = "UseDevelopmentStorage=true" },
            "files.azure_blob");
        Assert.Contains("127.0.0.1", blobFromConn.Uri.Host);

        var tableFromEntra = AzureStorageClientFactory.CreateTableServiceClient(
            new Dictionary<string, string>
            {
                ["table_endpoint"] = "https://entratable.table.core.windows.net",
                ["managed_identity_client_id"] = "00000000-0000-0000-0000-000000000001"
            },
            "actors.azure_table");
        Assert.Equal("entratable.table.core.windows.net", tableFromEntra.Uri.Host);

        var blobFromEntra = AzureStorageClientFactory.CreateBlobServiceClient(
            new Dictionary<string, string>
            {
                ["blob_endpoint"] = "https://entrablob.blob.core.windows.net",
                ["azure_managed_identity_client_id"] = "00000000-0000-0000-0000-000000000002"
            },
            "files.azure_blob");
        Assert.Equal("entrablob.blob.core.windows.net", blobFromEntra.Uri.Host);
    }

    [Fact]
    public void AllSevenStores_AuthenticateWithBearerTokenViaServiceClient()
    {
        var tableHandler = new RecordingHandler();
        var tableCred = new StubTokenCredential("table-bearer-token");
        var tableSvc = new TableServiceClient(
            new Uri("https://entratable.table.core.windows.net"),
            tableCred,
            new TableClientOptions { Transport = new HttpClientTransport(new HttpClient(tableHandler)) });

        _ = new AzureTableMemoryBackend("mem", MemoryKind.Kv, tableSvc, "MemTable");
        _ = new AzureTableActorStateStore(tableSvc, "ActorsTable");
        _ = new AzureTableAgentThreadStore(tableSvc, "ThreadsTable");
        _ = new AzureTableReminderStore(tableSvc, "RemindersTable");
        _ = new AzureTableInboxDocumentStore(tableSvc, "InboxTable");

        Assert.Equal(5, tableHandler.Requests.Count);
        Assert.True(tableCred.Calls >= 1);
        Assert.All(tableHandler.Requests, req =>
        {
            Assert.Equal("entratable.table.core.windows.net", req.RequestUri!.Host);
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("table-bearer-token", req.Headers.Authorization?.Parameter);
        });

        var blobHandler = new RecordingHandler();
        var blobCred = new StubTokenCredential("blob-bearer-token");
        var blobSvc = new BlobServiceClient(
            new Uri("https://entrablob.blob.core.windows.net"),
            blobCred,
            new BlobClientOptions { Transport = new HttpClientTransport(new HttpClient(blobHandler)) });

        _ = new AzureBlobMemoryBackend("mem", MemoryKind.Kv, blobSvc, "memcontainer");
        _ = new AzureBlobFileStore(blobSvc, "filescontainer");

        Assert.Equal(2, blobHandler.Requests.Count);
        Assert.True(blobCred.Calls >= 1);
        Assert.All(blobHandler.Requests, req =>
        {
            Assert.Equal("entrablob.blob.core.windows.net", req.RequestUri!.Host);
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("blob-bearer-token", req.Headers.Authorization?.Parameter);
        });
    }

    [Fact]
    public void RegisteredFactories_ReportEntraIdOptionsWhenConfigMissing()
    {
        AzureStoragePersistence.Register();
        var emptyOpts = new Dictionary<string, string>();

        var exActor = Assert.Throws<InvalidOperationException>(() =>
            ActorStateStoreFactory.Create(new ActorStoreBindingEntry("azure_table", Options: emptyOpts), Path.GetTempPath()));
        Assert.Contains("table_endpoint", exActor.Message);
        Assert.Contains("DefaultAzureCredential", exActor.Message);

        var exReminder = Assert.Throws<InvalidOperationException>(() =>
            ReminderStoreFactory.Create(new ActorStoreBindingEntry("azure_table", Options: emptyOpts), Path.GetTempPath()));
        Assert.Contains("table_endpoint", exReminder.Message);

        var exInbox = Assert.Throws<InvalidOperationException>(() =>
            InboxStoreFactory.Create(new ActorStoreBindingEntry("azure_table", Options: emptyOpts), Path.GetTempPath()));
        Assert.Contains("table_endpoint", exInbox.Message);

        var exThread = Assert.Throws<InvalidOperationException>(() =>
            AgentThreadStoreFactory.Create(new ThreadStoreBindingEntry("azure_table", Options: emptyOpts), Path.GetTempPath()));
        Assert.Contains("table_endpoint", exThread.Message);

        var exMemTable = Assert.Throws<InvalidOperationException>(() =>
            MemoryBackendFactory.Create("M", MemoryKind.Kv, new MemoryBindingEntry("azure_table", Options: emptyOpts), Path.GetTempPath()));
        Assert.Contains("table_endpoint", exMemTable.Message);

        var exMemBlob = Assert.Throws<InvalidOperationException>(() =>
            MemoryBackendFactory.Create("M", MemoryKind.Kv, new MemoryBindingEntry("azure_blob", Options: emptyOpts), Path.GetTempPath()));
        Assert.Contains("blob_endpoint", exMemBlob.Message);

        var exFileBlob = Assert.Throws<InvalidOperationException>(() =>
            FileStoreFactory.Create(new FileStoreBindingEntry("azure_blob", Options: emptyOpts), Path.GetTempPath()));
        Assert.Contains("blob_endpoint", exFileBlob.Message);
    }
}
