using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Server;

namespace AutoOrg.Tests;

public sealed class PluginDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public void Dispose() => _root.Delete(true);

    private string Run(int expected, params string[] args)
    {
        using var output = new StringWriter();
        int result = PluginCommands.Run([.. args, "--plugin-dir", _root.FullName], output, output);
        Assert.True(result == expected, output.ToString());
        return output.ToString();
    }

    [Fact]
    public void VerifySelectsTransitiveRequirementsAndExplainsDefaults()
    {
        var path = Path.Combine(_root.FullName, "bindings.toml");
        File.WriteAllText(path, """
            [actors]
            backend = "in_memory"
            [memories.archive]
            backend = "foundry_embeddings"
            """);
        string report = Run(0, "verify", "--bindings", path);
        Assert.Contains("required\tactor:in_memory\tbuilt-in", report);
        Assert.Contains("optional\tstorage:in_memory\tno package", report);
        Assert.Contains("default\tmemory:in_memory", report);
        Assert.Contains("dependency\tmodel:foundry\tfoundry", report);
        Assert.DoesNotContain("postgres", report);
    }

    [Fact]
    public void MissingRequirementsAreReportedTogetherWithoutValues()
    {
        var path = Path.Combine(_root.FullName, "bindings.toml");
        File.WriteAllText(path, """
            [actors]
            backend = "custom"
            [ingress]
            inbox = "on"
            [models.tiers.basic]
            provider = "absent"
            deployment = "private-value"
            [memories.archive]
            backend = "missing"
            """);
        var report = Run(1, "verify", "--bindings", path);
        Assert.Contains("Missing required exports: actor:custom, inbox:custom, memory:missing, model:absent", report);
        Assert.DoesNotContain("private-value", report);
    }

    [Fact]
    public void InspectDependenciesAndDoctorExplainTheCatalog()
    {
        using var manifest = JsonDocument.Parse(Run(0, "inspect", "local"));
        Assert.Equal("local", manifest.RootElement.GetProperty("id").GetString());
        Assert.Contains("Unknown plugin", Run(1, "inspect", "absent"));
        Assert.Contains("memory:foundry_embeddings -> model:foundry (foundry)", Run(0, "dependencies"));
        var report = Run(0, "doctor");
        Assert.Contains("local registered in", report);
        Assert.Contains("Resources were not started", report);
    }

    private sealed class Resource : IPluginLifecycle, IPluginHealth
    {
        public bool Fail { get; set; }
        public PluginHealth Health => Fail ? throw new Exception("private-value") : PluginHealth.Degraded;
        public ValueTask StartAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task HealthIsScopedToActiveResourcesAndContainsProbeFailures()
    {
        var providers = new ServerProviders();
        var resource = new Resource();
        var package = ServerPlugins.Bundled.First();
        PluginDiagnostics.Record(providers, package, "bundled");
        providers.RegisterLifecycle(resource);
        PluginDiagnostics.Registered(providers, package.Id, 0, Stopwatch.GetTimestamp());
        PluginDiagnostics.Report Read() => Assert.Single(PluginDiagnostics.Snapshot(providers));
        Assert.Equal("unknown", Read().Health);
        await using var lifetime = new PluginLifetime();
        await lifetime.StartAsync(providers, default);
        Assert.Equal("active", Read().State);
        Assert.Equal("degraded", Read().Health);
        resource.Fail = true;
        Assert.Equal("unhealthy", Read().Health);
        Assert.Empty(PluginDiagnostics.Snapshot(new ServerProviders()));
        await lifetime.StopAsync();
        Assert.Equal("stopped", Read().State);
        Assert.Equal("unknown", Read().Health);
    }

    [Fact]
    public async Task DiscoveryIncludesActivePackagesForAdmins()
    {
        var path = Path.Combine(_root.FullName, "bindings.toml");
        File.WriteAllText(path, "[server]\nadmin_api_key = \"test-admin-key\"");
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", BindHost = "127.0.0.1", ClusterMode = "none", EnableUi = true,
            BindingsPath = path, PluginDirectory = _root.FullName
        });
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        await server.App.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        using var response = await client.GetAsync("/mission/discovery");
        Assert.DoesNotContain("registrationMs", await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Add("X-AutoOrg-Api-Key", "test-admin-key");
        var report = await client.GetFromJsonAsync<JsonElement>("/mission/discovery");
        Assert.Contains(report.GetProperty("plugins").EnumerateArray(), p => p.GetProperty("state").GetString() == "active");
        Assert.DoesNotContain(_root.FullName, report.GetRawText());
    }
}
