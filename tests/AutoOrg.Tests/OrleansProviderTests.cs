using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Server;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;

namespace AutoOrg.Tests;

public sealed class OrleansProviderTheoryAttribute : TheoryAttribute
{
    public OrleansProviderTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_ORLEANS") != "1")
            Skip = "Run scripts/verify_orleans.sh for disposable PostgreSQL and Redis end-to-end coverage.";
    }
}

public sealed class OrleansProviderTests
{
    [Theory]
    [InlineData(null, null, null, false, "memory")]
    [InlineData(null, "azure-connection", null, false, "azure")]
    [InlineData(null, null, "https://example.table.core.windows.net", false, "azure")]
    [InlineData(null, "azure-connection", null, true, "memory")]
    [InlineData("POSTGRES", "Host=localhost", null, false, "postgres")]
    [InlineData("redis", "localhost:6379", null, false, "redis")]
    public void ProviderSelectionPreservesDefaults(string? provider, string? connection, string? uri, bool localhost, string expected)
    {
        var options = new AutoOrgServerOptions
        {
            OrleansProvider = provider, OrleansStorageConn = connection,
            OrleansTableUri = uri, OrleansUseLocalhost = localhost
        };
        Assert.Equal(expected, options.EffectiveOrleansProvider);
    }

    [Theory]
    [InlineData("postgrez", "connection", false)]
    [InlineData("postgres", null, false)]
    [InlineData("redis", "", false)]
    [InlineData("azure", null, false)]
    [InlineData("redis", "connection", true)]
    public async Task InvalidProviderConfigurationFailsBeforeLoadingSpec(string provider, string? connection, bool localhost)
    {
        var options = new AutoOrgServerOptions
        {
            ClusterMode = "orleans", SpecPath = "does-not-exist.aorg",
            OrleansProvider = provider, OrleansStorageConn = connection,
            OrleansTableUri = null, OrleansUseLocalhost = localhost
        };
        await Assert.ThrowsAsync<ArgumentException>(() => ApplianceHostBuilder.BuildAsync(options));
    }

    [Fact]
    public void ProviderCanBeSelectedOnCommandLine()
        => Assert.Equal("postgres", AutoOrgServerOptions.ParseArgs(["--orleans-provider", "postgres"]).OrleansProvider);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [OrleansProviderTheory]
    [InlineData("postgres", "AUTOORG_ORLEANS_POSTGRES")]
    [InlineData("redis", "AUTOORG_ORLEANS_REDIS")]
    public async Task TwoSilosShareStateAndRecoverStateDeduplicationAndRealReminderAfterRestart(string provider, string connectionVariable)
    {
        var connection = Environment.GetEnvironmentVariable(connectionVariable);
        Assert.False(string.IsNullOrWhiteSpace(connection), $"Missing {connectionVariable}.");
        var directory = Path.Combine(Path.GetTempPath(), $"aorg-orleans-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var org = $"Provider{Guid.NewGuid():N}";
        var spec = $$"""
            org {{org}} version "1.0.0" {
              msg Add(id: Id, amount: Int)
              msg Arm(id: Id)
              actor Counter keyed_by(id: Id) {
                state { total: Int = 0 fired: Int = 0 }
                on a: Add from Client { total = total + a.amount }
                on a: Arm from Client { schedule_reminder wake after 1m }
                on reminder wake { fired = fired + 1 }
              }
            }
            """;
        var specPath = Path.Combine(directory, "provider.aorg");
        await File.WriteAllTextAsync(specPath, spec);

        async Task<BuiltApplianceServer> Build()
            => await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, ClusterMode = "orleans", OrleansProvider = provider,
                OrleansStorageConn = connection, OrleansTableUri = null,
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                Port = FreePort(), BindHost = "127.0.0.1", PodIp = "127.0.0.1",
                OrleansSiloPort = FreePort(), OrleansGatewayPort = FreePort()
            });

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        static string Url(BuiltApplianceServer server, string path) => server.App.Urls.Single() + path;
        async Task<string> Send(BuiltApplianceServer server, string type, string envelopeId, int amount = 0)
        {
            using var response = await http.PostAsJsonAsync(Url(server, $"/v1/ingress/Counter/{type}"),
                new { sender = "Client", envelopeId, correlationId = "entity", payload = new { id = "entity", amount } });
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("outcome").GetString()!;
        }
        async Task<(int Total, int Fired, int Processed)> State(BuiltApplianceServer server)
        {
            using var json = JsonDocument.Parse(await http.GetStringAsync(Url(server, "/v1/state/Counter/entity")));
            var fields = json.RootElement.GetProperty("fields");
            return (fields.GetProperty("total").GetInt32(), fields.GetProperty("fired").GetInt32(),
                json.RootElement.GetProperty("processedCount").GetInt32());
        }

        try
        {
            await using (var first = await Build())
            await using (var second = await Build())
            {
                await first.App.StartAsync();
                await second.App.StartAsync();
                var management = second.App.Services.GetRequiredService<IGrainFactory>().GetGrain<IManagementGrain>(0);
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while ((await management.GetDetailedHosts(true)).Count(h => h.Status == SiloStatus.Active) != 2 && DateTime.UtcNow < deadline)
                    await Task.Delay(200);
                Assert.Equal(2, (await management.GetDetailedHosts(true)).Count(h => h.Status == SiloStatus.Active));
                using var health = await http.GetAsync(Url(second, "/healthz"));
                health.EnsureSuccessStatusCode();
                Assert.Equal("Committed", await Send(first, "Add", "add-1", 10));
                Assert.Equal("Committed", await Send(second, "Add", "add-2", 7));
                Assert.Equal((17, 0, 2), await State(second));
                await first.App.StopAsync();
                Assert.Equal((17, 0, 2), await State(second));
                Assert.Equal("Committed", await Send(second, "Arm", "arm"));
                await second.App.StopAsync();
            }

            await using var restarted = await Build();
            await restarted.App.StartAsync();
            try
            {
                Assert.Equal((17, 0, 3), await State(restarted));
                Assert.Equal("DuplicateIgnored", await Send(restarted, "Add", "add-1", 10));
                Assert.Equal((17, 0, 3), await State(restarted));
                // Wait for the provider's actual reminder delivery, never the test-only trigger.
                var deadline = DateTime.UtcNow.AddSeconds(150);
                while ((await State(restarted)).Fired == 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(500);
                Assert.Equal((17, 1, 4), await State(restarted));
                Assert.Equal("Committed", await Send(restarted, "Add", "add-3", 5));
                Assert.Equal((22, 1, 5), await State(restarted));
            }
            finally { await restarted.App.StopAsync(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
