using AutoOrg.Persistence.AzureStorage;
using Azure.Data.Tables;
using Xunit;

namespace AutoOrg.Tests;

public sealed class TablePersistenceProviderContractTests
{
    [PersistenceProviderFact]
    public async Task TableTurnsFenceStaleCommitsAndCoordinateWithPython()
    {
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_AZURE")!;
        var name = "Turns" + Guid.NewGuid().ToString("N");
        var table = new TableClient(connection, name);
        var store = new AzureTableActorStateStore(connection, name);
        try
        {
            TableEntity Lease() => Assert.Single(table.Query<TableEntity>(), e => e.ContainsKey("LockOwner"));
            await ActorLeaseContract.VerifyAsync(store, new AzureTableActorStateStore(connection, name),
                () => Task.FromResult(Lease().ETag.ToString()), async () =>
            {
                var row = Lease();
                row["ExpiresAtMs"] = "0";
                await table.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace);
            }, "table", name);
        }
        finally { await table.DeleteAsync(); }
    }
}
