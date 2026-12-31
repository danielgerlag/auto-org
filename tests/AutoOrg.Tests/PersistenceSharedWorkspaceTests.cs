using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Workspace locks on a real database, where each lock has its own session and none is reentrant.</summary>
public sealed class PersistenceSharedWorkspaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aorg-ws-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string Connection => Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")
        ?? throw new InvalidOperationException("Required provider configuration AUTOORG_PERSISTENCE_POSTGRES is unavailable.");

    [PersistenceProviderFact]
    public async Task PostgresToolInTheAgentsOwnWorkspaceDoesNotWaitForItsTurn()
    {
        var key = Guid.NewGuid().ToString("N");
        var outputs = new List<string?>();
        var toml = SharedWorkspaceLockTests.BindingsToml(_root, [], tool: "Builder");
        await using var engine = SharedWorkspaceLockTests.CreateEngine(
            OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(toml), SharedWorkspaceLockTests.Bundle.Spec, null), SharedWorkspaceLockTests.Bundle,
            SharedWorkspaceLockTests.CallShell(outputs), new PostgresAgentThreadStore(Connection));

        await engine.SubmitExternalAsync(key, "Client", "Builder", "Build", new Dictionary<string, object?> { ["id"] = key }, key)
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("git version", Assert.Single(outputs));
    }
}
