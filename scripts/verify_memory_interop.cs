#:project ../src/core/AutoOrg.Runtime/AutoOrg.Runtime.csproj
#:project ../src/maf/AutoOrg.Persistence.AzureStorage/AutoOrg.Persistence.AzureStorage.csproj

using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Persistence.AzureStorage;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;

AppContext.SetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", true);
if (args.Length != 2 || args[0] is not ("seed" or "finish"))
    throw new ArgumentException("Expected: seed|finish <directory>");
var phase = args[0];
var directory = args[1];
var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_AZURE")
    ?? throw new InvalidOperationException("AUTOORG_PERSISTENCE_AZURE is required.");
var container = Environment.GetEnvironmentVariable("AUTOORG_INTEROP_CONTAINER")
    ?? throw new InvalidOperationException("AUTOORG_INTEROP_CONTAINER is required.");
const string key = "key:/\u00e9";
const string dotnetContent = "from-dotnet\n{\"literal\":true} \u6771\u4eac";
const string pythonContent = "from-python\n{\"literal\":true} \u6771\u4eac";
var stores = new Dictionary<string, IMemoryStoreBackend>
{
    ["kv"] = new JsonFileKvMemoryBackend("Store", Path.Combine(directory, "kv.json")),
    ["artifact"] = new ContentAddressedArtifactBackend("Store", Path.Combine(directory, "artifacts")),
    ["semantic"] = new FoundrySemanticMemoryBackend("Store", Path.Combine(directory, "semantic.json"), (_, _) => [1, 0]),
    ["blob"] = new AzureBlobMemoryBackend("Store", MemoryKind.Kv, connection, container)
};
foreach (var (name, store) in stores)
{
    if (phase == "seed")
    {
        store.WriteOrAppend(key, dotnetContent, "dotnet");
        store.Propose("promote-dotnet", "dotnet");
        store.Propose("discard-dotnet", "dotnet");
        Require(store.ReadAll().Count == 1, $"{name}: proposals leaked into canonical memory");
    }
    else
    {
        Require(store.ReadAll().Count == (name == "blob" ? 5 : 3), $"{name}: Python canonical writes missing or duplicated");
        Require(store.ReadAll().Any(item => item.EndsWith(pythonContent, StringComparison.Ordinal)), $"{name}: Python content changed");
        var expected = name == "blob" ? new[] { "discard-python", "promote-python", "retry-python" } : ["discard-python", "promote-python"];
        Require(store.PeekStaged().Select(p => p.Entry).Order().SequenceEqual(expected), $"{name}: Python quarantine changed");
        if (store.Kind == MemoryKind.Kv)
            Require(store.Query("python-key", 1).Single().EndsWith(pythonContent, StringComparison.Ordinal), $"{name}: exact query failed");
        Require(store.CurateStaged(entry => entry != "discard-python") == (name == "blob" ? 2 : 1), $"{name}: curation failed");
        if (store.Kind == MemoryKind.Kv)
            store.WriteOrAppend(key, "replacement-dotnet", "dotnet");
        else
            store.WriteOrAppend(null, "finished-dotnet", "dotnet");
        Require(store.PeekStaged().Count == 0, $"{name}: decisions were not durable");
        Require(store.ReadAll().Count == (name == "blob" ? 6 : name == "kv" ? 4 : 5), $"{name}: retry duplicated a promotion");
    }
}
if (phase == "seed")
{
    var blob = stores["blob"];
    blob.Propose("retry-dotnet", "dotnet");
    var client = new BlobContainerClient(connection, container);
    var staged = client.GetBlobs().Where(b => b.Name.Contains("/staged/", StringComparison.Ordinal)).Single(b =>
    {
        using var entry = JsonDocument.Parse(client.GetBlobClient(b.Name).DownloadContent().Value.Content.ToString());
        return entry.RootElement.GetProperty("Entry").GetString() == "retry-dotnet";
    });
    var lease = client.GetBlobClient(staged.Name).GetBlobLeaseClient();
    lease.Acquire(TimeSpan.FromSeconds(60));
    try
    {
        try
        {
            blob.CurateMatchingStaged("retry-dotnet", "curator");
            throw new InvalidOperationException("Blob curation ignored the staged blob's lease.");
        }
        catch (RequestFailedException error) when (error.Status == 412) { }
        Require(blob.ReadAll().Count == 2 && blob.PeekStaged().Count == 3, "Blob: failed deletion lost a proposal");
    }
    finally { lease.Release(); }
}
Console.WriteLine($".NET memory interoperability {phase}: {stores.Count} backends passed.");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
