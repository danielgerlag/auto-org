using AutoOrg.Persistence.Cosmos;
using Microsoft.Azure.Cosmos;
using Xunit;

namespace AutoOrg.Tests;

public sealed class TurnCosmosProviderContractTests
{
    [CosmosProviderFact]
    public async Task CosmosTurnsFenceStaleCommitsAndCoordinateWithPython()
    {
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_COSMOS")!;
        using var client = new CosmosClient(connection, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true
        });
        var name = "turns-" + Guid.NewGuid().ToString("N");
        var store = new CosmosActorStateStore(client, "autoorg", name);
        var container = client.GetContainer("autoorg", name);
        try
        {
            async Task<string> LeaseId()
            {
                using var query = container.GetItemQueryIterator<string>(
                    "SELECT VALUE c.id FROM c WHERE c.kind = 'actor_lock'");
                return Assert.Single(await query.ReadNextAsync());
            }
            var pk = new PartitionKey("Counter");
            async Task<string> Tag() => (await container.ReadItemAsync<object>(await LeaseId(), pk)).ETag;
            await ActorLeaseContract.VerifyAsync(store, new CosmosActorStateStore(client, "autoorg", name), Tag, async () =>
            {
                var id = await LeaseId();
                await container.PatchItemAsync<object>(id, pk,
                    [PatchOperation.Set("/expiresAtMs", 0L)]);
            }, "cosmos", name);
        }
        finally { await container.DeleteContainerAsync(); }
    }
}
