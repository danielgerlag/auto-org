using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using AutoOrg.Core;
using System.Net.Http.Json;
using AutoOrg.Runtime.Maf;
using System.Runtime.Loader;
using AutoOrg.Runtime;
using AutoOrg.Plugin.Abstractions;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

public sealed class PluginPackageTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private string Root => Path.Combine(_temp.FullName, "plugins");
    private string Archive => Path.Combine(_temp.FullName, "package.zip");
    public void Dispose() => _temp.Delete(true);

    private string Package(string id = "sample", int contract = 1, string entry = "AutoOrg.Tests.dll",
        bool deps = true, string? extra = null, string? export = null, int schema = 2, Type? entryType = null,
        Dictionary<string, string[]>? requires = null, string[]? additionalExports = null)
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            using (var stream = zip.CreateEntry("plugin.json").Open())
                JsonSerializer.Serialize(stream, new
                {
                    schemaVersion = schema,
                    exports = export is null ? new[] { "messaging:fixture", "messaging:mapping-test" } : new[] { export }.Concat(additionalExports ?? []).ToArray(),
                    entryType = export is null ? null : (entryType ?? typeof(CustomMemory)).FullName,
                    requires, contractVersion = contract, id, version = "1.0.0", entryAssembly = entry
                });
            zip.CreateEntryFromFile(typeof(PluginPackageTests).Assembly.Location, "AutoOrg.Tests.dll");
            if (deps)
                zip.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, "AutoOrg.Tests.deps.json"), "AutoOrg.Tests.deps.json");
            using (var stream = zip.CreateEntry("runtimes/linux-x64/native/lib.so").Open())
                stream.WriteByte(42);
            if (extra != null) zip.CreateEntry(extra);
        }
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Archive)));
    }

    [Fact]
    public void BundlesAreRealPackagesWithExactExports()
    {
        var packages = ServerPlugins.Bundled.ToDictionary(p => p.Id);
        Assert.Equal(["bedrock", "copilot-sdk", "docker", "foundry", "github-copilot", "local", "openrouter", "postgres", "vertex"],
            packages.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["actor:postgres", "inbox:postgres", "memory:postgres_kv", "memory:postgres_log", "reminder:postgres", "storage:postgres", "thread:postgres"],
            packages["postgres"].Exports.Order(StringComparer.Ordinal));
        var loaded = ServerPlugins.Load(null);
        Assert.Empty(loaded.Messaging);
        Assert.Equal(packages.Values.SelectMany(p => p.Exports).Order(StringComparer.Ordinal), loaded.Exports);
        Assert.Equal(6, loaded.Models.Count());
        Assert.All(loaded.Models, factory => Assert.NotSame(System.Runtime.Loader.AssemblyLoadContext.Default,
            System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(factory.GetType().Assembly)));
        Assert.Contains("sandbox:local_dir", loaded.Exports);
        Assert.Contains("sandbox:docker", loaded.Exports);
        Assert.DoesNotContain("memory:postgres_pgvector", loaded.Exports);
        Assert.DoesNotContain("file:s3", loaded.Exports);
        Assert.DoesNotContain("sandbox:k8s_agent_sandbox", loaded.Exports);
    }

    [Fact]
    public void ServerUsesPackagedCapabilities()
    {
        var provider = ServerPlugins.Storage("postgres");
        Assert.NotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(provider.GetType().Assembly));
        var invariant = provider.RegisterAdoNetDriver();
        var factory = System.Data.Common.DbProviderFactories.GetFactory(invariant);
        Assert.Same(AssemblyLoadContext.GetLoadContext(provider.GetType().Assembly),
            AssemblyLoadContext.GetLoadContext(factory.GetType().Assembly));
        Assert.NotNull(ServerPlugins.Model<IModelAuthenticationProvider>("foundry"));
        Assert.NotNull(ServerPlugins.Model<ISandboxCredentialProvider>("foundry"));
        Assert.NotNull(ServerPlugins.Model<IModelSignInProvider>("openrouter"));
        Assert.NotNull(ServerPlugins.Model<IModelPricingProvider>("openrouter"));
        Assert.NotNull(ServerPlugins.Model<IModelCatalogProvider>("openrouter"));
        Assert.NotNull(ServerPlugins.Model<IModelConnectionProvider>("github_copilot"));
        Assert.Throws<InvalidOperationException>(() => ServerPlugins.Storage("missing"));
        Assert.Throws<InvalidOperationException>(() => ServerPlugins.Model<IModelSignInProvider>("bedrock"));
    }

    [Fact]
    public async Task PackagedChatDriverAcceptsHostRetryPolicy()
    {
        var tier = new ModelTierBinding("test", Provider: "openrouter");
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding> { ["tier"] = tier },
            new Dictionary<string, DecisionTierBinding>(), Providers: OrgRuntimeConfig.Section("openrouter", ("api_key", "test-only")));
        var plugins = ServerPlugins.Load(null, config);
        await using var driver = Assert.Single(plugins.Models).Create(config);
        Assert.NotNull(driver.TryCreateChatClient(tier));
    }

    [PersistenceProviderFact]
    public async Task PostgresPackageOwnsHostedData()
    {
        var options = new Dictionary<string, string>
        {
            ["connection_string"] = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")!
        };
        var db = ServerPlugins.Storage("postgres").OpenHosted(options, new SecretSealer([Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))]));
        var id = Guid.NewGuid().ToString("N");
        var person = db.Recognize(id, "issuer", id, "Test");
        Assert.Contains(person, db.People());
        db.For(id).Keep("once", "value", TimeSpan.FromMinutes(1));
        Assert.Equal("value", db.For(id).Take("once"));
        Assert.Null(db.For(id).Take("once"));
        await db.AppendAsync([(id, "test", "line")], null, default);
        Assert.Equal("line", Assert.Single(db.Restore(id, "test", 1)).Line);
        using var registry = db.Registry();
        Assert.IsAssignableFrom<ISharedOrgRegistryStore>(registry);
        Assert.IsAssignableFrom<IPagedRoleTaskStore>(db.Tasks());
        (db.Reminders as IDisposable)?.Dispose();
    }

    [Fact]
    public void BindingsSelectWholePackages()
    {
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding> { ["tier"] = new("test", Provider: "vertex") },
            new Dictionary<string, DecisionTierBinding>(), ActorBinding: new("postgres"));
        var selected = ServerPlugins.Load(null, config);
        Assert.Equal("vertex", Assert.Single(selected.Models).Name);
        Assert.Contains("memory:postgres_log", selected.Exports);
        Assert.Contains("inbox:postgres", selected.Exports);
        Assert.DoesNotContain("sandbox:docker", selected.Exports);
    }

    private sealed class CustomFailure : System.Data.Common.DbException
    {
        public override string SqlState => "XX999";
    }

    [Fact]
    public async Task InstalledStorageClassifiesErrorsOnlyInItsOwnHost()
    {
        PluginPackages.Install(Root, Archive, Package(export: "storage:custom", entryType: typeof(PluginLifetimeTests.Storage)));
        var options = new AutoOrgServerOptions
        {
            Mode = "api", BindHost = "127.0.0.1", ClusterMode = "none", PluginDirectory = Root
        };
        var failure = new CustomFailure();
        Assert.False(StoreErrorHttp.IsTransientStoreError(failure, out _));
        await using var server = await ApplianceHostBuilder.BuildAsync(options);
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        server.App.MapGet("/storage-error", () => { throw new AggregateException(failure); });
        await server.App.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        using var response = await client.GetAsync("/storage-error");
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
        Assert.Contains(StoreErrorHttp.StoreUnavailableCode, await response.Content.ReadAsStringAsync());
        Assert.False(StoreErrorHttp.IsTransientStoreError(failure, out _));
        var running = server.App.Services.GetRequiredService<ServerProviders>();
        var another = ServerPlugins.Load(Root);
        Assert.Same(running.Storage["custom"].GetType(), another.Storage["custom"].GetType());
        Assert.NotSame(running.Storage["custom"], another.Storage["custom"]);
        Assert.False(StoreErrorHttp.IsTransientStoreError(failure, out _, another));
        var attempts = 0;
        var result = await StartupRetry.RunWithPluginsAsync(_ => ++attempts == 1
            ? Task.FromException<int>(failure) : Task.FromResult(attempts),
            TimeSpan.FromMinutes(1), TextWriter.Null, () => running, delay: (_, _) => Task.CompletedTask);
        Assert.Equal(2, result);
    }

    public sealed class CustomMemory : IAutoOrgPlugin
    {
        public void Register(ServerProviders providers)
            => providers.RegisterMemory("sample_kv", (name, kind, _, _, _) => new InMemoryStoreBackend(name, kind));
    }

    private const string MemorySource = """
        org Boards version "1.0"
        msg Ping(id: Id)
        memory Board : kv Internal
        actor Desk[id: Id] {
          state { last = 0 }
          on m: Ping from Client { last = 1 }
        }
        """;
    private const string MemoryToml = "[memories.Board]\nbackend = \"sample_kv\"";

    [Fact]
    public async Task ApiDeploymentUsesOnlyTheOperatorsPluginDirectory()
    {
        PluginPackages.Install(Root, Archive, Package(export: "memory:sample_kv"));
        var options = new AutoOrgServerOptions
        {
            Mode = "api", BindHost = "127.0.0.1", ClusterMode = "none", ProofPolicyOverride = ProofPolicy.DevBfs,
            PluginDirectory = Root
        };
        await using var server = await ApplianceHostBuilder.BuildAsync(options);
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        await server.App.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        using var response = await client.PostAsJsonAsync("/v1/orgs/boards/deploy", new { aorgSource = MemorySource, bindingsToml = MemoryToml });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Throws<InvalidOperationException>(() => MemoryBackendFactory.Create("Board", MemoryKind.Kv, new("sample_kv"), Root));
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() => ApplianceHostBuilder.BuildAsync(options with { PluginDirectory = Root + "-missing" }));
    }

    [Fact]
    public async Task DesktopUsesOwnersPackageOnlyWhenLive()
    {
        PluginPackages.Install(Root, Archive, Package(export: "memory:sample_kv"));
        var desktop = new DesktopProfile(Path.Combine(_temp.FullName, "home"), 47999, null, null, Root);
        var spec = AorgParser.Parse(MemorySource);
        var record = new OrgDeploymentRecord("boards", 1, "active", "Boards", "1", "", "", "", "", MemoryToml, DateTimeOffset.UtcNow)
            { ToolMode = OrgDeploymentRecord.LiveMode };
        Assert.Equal("json_kv", desktop.EffectiveBindings(record with { ToolMode = "draft" }, spec).MemoryBindings["Board"].Backend);
        var binding = desktop.EffectiveBindings(record, spec).MemoryBindings["Board"];
        Assert.IsType<InMemoryStoreBackend>(MemoryBackendFactory.Create("Board", MemoryKind.Kv, binding, Root, null, desktop.Plugins));
        await using var server = await ApplianceHostBuilder.BuildAsync(desktop.ToOptions());
        server.App.Lifetime.StopApplication();
    }

    [Fact]
    public void OperatorSelectsAlternativeHostedStorageWithoutSharingSettingsWithOtherPlugins()
    {
        PluginPackages.Install(Root, Archive, Package(export: "storage:alternative", entryType: typeof(StorageCapabilityTests.Alternative),
            additionalExports: ["actor:alternative", "inbox:alternative", "reminder:alternative", "thread:alternative", "memory:alt_kv", "memory:alt_log"]));
        var env = new Dictionary<string, string>
        {
            ["AORG_PLUGIN_DIR"] = Root, ["AORG_HOSTED_PLUGIN_EXPORTS"] = "memory:alt_kv,memory:postgres_kv",
            ["AORG_HOSTED_STORAGE"] = "alternative", ["AORG_POSTGRES"] = "unrelated",
            ["AORG_PUBLIC_URL"] = "http://localhost:8080", ["AORG_SECRET_KEYS"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["AORG_OIDC_ISSUER"] = "https://identity.example", ["AORG_OIDC_CLIENT_ID"] = "test", ["AORG_OIDC_CLIENT_SECRET"] = "test"
        };
        HostedOptions Read() => HostedOptions.Read(key => env.GetValueOrDefault(key));
        Assert.Contains("Missing alternative database settings", Assert.Throws<InvalidOperationException>(Read).Message);
        env["AORG_HOSTED_STORAGE_CONNECTION"] = "host-settings";
        var hosted = Read();
        Assert.Equal("alternative", hosted.StorageName);
        Assert.Equal("alt_log", hosted.Policy.MemoryDefaults.LogMemory);
        var own = hosted.Policy.Scope(new("alt_kv"), "scope", "board", hosted.StorageOptions);
        var other = hosted.Policy.Scope(new("postgres_kv"), "scope", "board", hosted.StorageOptions);
        Assert.Equal("host-settings", own.Options!["connection_string"]);
        Assert.False(other.Options!.ContainsKey("connection_string"));
        Assert.Equal("Alternative host opened.", Assert.Throws<InvalidOperationException>(() => new HostedServer(hosted)).Message);
    }

    [Fact]
    public void HostedExportsAreExplicitAndCannotSupplyHostOptions()
    {
        PluginPackages.Install(Root, Archive, Package(export: "memory:sample_kv"));
        var plugins = ServerPlugins.Load(Root);
        var defaults = HostedPluginPolicy.Create(plugins, null);
        var allowed = HostedPluginPolicy.Create(plugins, "memory:sample_kv,model:openrouter");
        var database = new Dictionary<string, string> { ["connection_string"] = "host-only" };
        Assert.False(allowed.Scope(new("sample_kv"), "scope", "board", database).Options!.ContainsKey("connection_string"));
        var postgres = HostedPluginPolicy.Create(plugins, "memory:postgres_kv");
        Assert.Equal("host-only", postgres.Scope(new("postgres_kv"), "scope", "board", database).Options!["connection_string"]);
        var outbound = new OutboundHttp(publicOnly: true);
        void Check(HostedPluginPolicy policy, string toml) => HostedBindings.Check(DesktopProfile.ParseAnywhere(toml), outbound, policy);
        Assert.Throws<OrgBindingsValidationException>(() => Check(defaults, MemoryToml));
        Check(allowed, MemoryToml);
        foreach (var option in new[] { "path", "deployment", "scope", "connection_string", "plugin_dir" })
            Assert.Throws<OrgBindingsValidationException>(() => Check(allowed, MemoryToml + $"\n{option} = \"other\""));
        Assert.Throws<OrgBindingsValidationException>(() => Check(allowed, "[models.tiers.a]\nprovider = \"github_copilot\"\ndeployment = \"test\""));
        Assert.Throws<InvalidOperationException>(() => HostedPluginPolicy.Create(plugins, "storage:postgres"));
        Assert.Throws<InvalidOperationException>(() => HostedPluginPolicy.Create(plugins, "memory:missing"));
        Assert.Throws<InvalidOperationException>(() => HostedPluginPolicy.Create(plugins, "model:copilot_sdk"));
        Assert.Empty(HostedPluginPolicy.Create(plugins, "none").Models);
    }

    [PersistenceProviderFact]
    public async Task HostedServerUsesAdministratorPackagesWithSeparateStoreNames()
    {
        PluginPackages.Install(Root, Archive, Package(export: "memory:sample_kv"));
        var env = new Dictionary<string, string>
        {
            ["AORG_PLUGIN_DIR"] = Root, ["AORG_HOSTED_PLUGIN_EXPORTS"] = "memory:sample_kv",
            ["AORG_PUBLIC_URL"] = "http://localhost:8080", ["AORG_POSTGRES"] = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")!,
            ["AORG_SECRET_KEYS"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["AORG_OIDC_ISSUER"] = "https://identity.example", ["AORG_OIDC_CLIENT_ID"] = "test", ["AORG_OIDC_CLIENT_SECRET"] = "test"
        };
        var options = HostedOptions.Read(key => env.GetValueOrDefault(key));
        var hosted = new HostedServer(options);
        var profile = new DesktopProfile(hosted);
        var spec = AorgParser.Parse(MemorySource);
        MemoryBindingEntry Binding(char owner)
        {
            var id = new string(owner, HostedServer.KeyLength) + "-boards";
            var record = new OrgDeploymentRecord(id, 1, "active", "Boards", "1", "", "", "", "", MemoryToml, DateTimeOffset.UtcNow)
                { ToolMode = OrgDeploymentRecord.LiveMode };
            return profile.EffectiveBindings(record, spec).MemoryBindings["Board"];
        }
        var first = Binding('a');
        Assert.NotNull(first.StoreName);
        Assert.NotEqual(first.StoreName, Binding('b').StoreName);
        Assert.IsType<InMemoryStoreBackend>(MemoryBackendFactory.Create("Board", MemoryKind.Kv, first, Root, null, profile.Plugins));
        var hostOptions = profile.ToOptions();
        using var registry = hostOptions.RegistryStoreOverride;
        await using var server = await ApplianceHostBuilder.BuildAsync(hostOptions);
        server.App.Lifetime.StopApplication();
        (hosted.Reminders as IDisposable)?.Dispose();
    }

    [Fact]
    public void MemoryIsScopedAndOnlyRequestedBinariesLoad()
    {
        var hash = Package(export: "memory:sample_kv");
        PluginPackages.Install(Root, Archive, hash);
        var binding = new MemoryBindingEntry("sample_kv");
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>());
        var selected = config with { MemoryBindings = new Dictionary<string, MemoryBindingEntry> { ["board"] = binding } };
        var plugins = ServerPlugins.Load(Root, selected);
        Assert.Contains("memory:sample_kv", plugins.Exports);
        var backend = MemoryBackendFactory.Create("board", MemoryKind.Kv, binding, Root, embedder: null, plugins: plugins);
        Assert.IsType<InMemoryStoreBackend>(backend);
        Assert.Throws<InvalidOperationException>(() => MemoryBackendFactory.Create("board", MemoryKind.Kv, binding, Root));
        Assert.Empty(plugins.Messaging);
        Assert.Contains("memory:json_kv", plugins.Exports);
        Assert.DoesNotContain("actor:postgres", plugins.Exports);
        Assert.DoesNotContain("sandbox:docker", plugins.Exports);
        var writer = new StringWriter();
        Assert.Equal(0, PluginCommands.Run(["verify", "--all", "--plugin-dir", Root], writer, writer));
        Assert.Contains("Verified memory:sample_kv", writer.ToString());
        File.Delete(Path.Combine(Root, "sample", "AutoOrg.Tests.deps.json"));
        Assert.DoesNotContain("memory:sample_kv", ServerPlugins.Load(Root, config).Exports);
        Assert.Throws<OrgBindingsValidationException>(() => ServerPlugins.Load(Root, selected));
        Assert.Equal(1, PluginCommands.Run(["verify", "--all", "--plugin-dir", Root], writer, writer));
    }

    [Fact]
    public void InstallRejectsAnotherOwnerOfAnInstalledExport()
    {
        PluginPackages.Install(Root, Archive, Package(export: "memory:sample_kv"));
        File.Delete(Archive);
        var hash = Package(id: "other", export: "memory:SAMPLE_KV");
        var error = Assert.Throws<InvalidDataException>(() => PluginPackages.Install(Root, Archive, hash));
        Assert.Contains("'sample'", error.Message);
        Assert.Contains("'other'", error.Message);
        Assert.Equal("sample", Path.GetFileName(Assert.Single(Directory.EnumerateFileSystemEntries(Root))));
    }

    [Theory]
    [InlineData("memory:unknown", "model:vertex")]
    [InlineData("memory:sample_kv", "unknown:vertex")]
    [InlineData("memory:sample_kv", "memory:SAMPLE_KV")]
    public void InvalidDependencyDoesNotCommit(string export, string dependency)
    {
        var hash = Package(export: "memory:sample_kv", requires: new() { [export] = [dependency] });
        Assert.Throws<InvalidDataException>(() => PluginPackages.Install(Root, Archive, hash));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Fact]
    public void InstalledExportSelectsInstalledAndBundledDependencies()
    {
        PluginPackages.Install(Root, Archive, Package(export: "memory:sample_kv",
            requires: new() { ["memory:sample_kv"] = ["storage:custom"] }));
        File.Delete(Archive);
        PluginPackages.Install(Root, Archive, Package(id: "storage", export: "storage:custom",
            entryType: typeof(PluginLifetimeTests.Storage),
            requires: new() { ["storage:custom"] = ["model:vertex"] }));
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>(),
            MemoryBindings: new Dictionary<string, MemoryBindingEntry> { ["board"] = new("sample_kv") });
        var loaded = ServerPlugins.Load(Root, config);
        Assert.Contains("storage:custom", loaded.Exports);
        Assert.Equal("vertex", Assert.Single(loaded.Models).Name);
    }

    [Fact]
    public void ResolveOnlyFollowsDependenciesOfSelectedExportsInRegistrationOrder()
    {
        var local = ServerPlugins.Bundled.Single(p => p.Id == "local");
        var foundry = ServerPlugins.Bundled.Single(p => p.Id == "foundry");
        var consumer = new PluginManifest(2, 1, "consumer", "1.0.0", "Consumer.dll", ["memory:custom"],
            Requires: new() { ["memory:custom"] = ["memory:foundry_embeddings"] });
        PluginManifest[] packages = [consumer, local, foundry];
        var selected = new HashSet<string> { "memory:in_memory" };
        Assert.Equal(local, Assert.Single(PluginCatalog.Resolve(packages, selected)));
        selected.Add("memory:custom");
        Assert.Equal(["foundry", "local", "consumer"], PluginCatalog.Resolve(packages, selected).Select(p => p.Id));
        Assert.Contains("model:foundry", Assert.Throws<InvalidDataException>(
            () => PluginCatalog.Resolve([consumer, local], selected)).Message);
        var cyclic = foundry with { Requires = new() { ["model:foundry"] = ["memory:custom"] } };
        Assert.Contains("cycle", Assert.Throws<InvalidDataException>(
            () => PluginCatalog.Resolve([consumer, local, cyclic], null)).Message);
    }

    [Fact]
    public void LegacyPackagesRetainTheirImplicitDependencies()
    {
        var json = """
            {"schemaVersion":2,"contractVersion":1,"id":"pgvector","version":"1.0.0",
             "entryAssembly":"Pgvector.dll","entryType":"Pgvector.Plugin","exports":["memory:postgres_pgvector"]}
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var manifest = PluginPackages.Parse(stream, "pgvector");
        Assert.Equal("model:foundry", Assert.Single(manifest.Requires!["memory:postgres_pgvector"]));
    }

    [Theory]
    [InlineData("local", "memory:sample")]
    [InlineData("other", "memory:postgres_log")]
    public void CannotShadowBundledPackages(string id, string export)
    {
        var hash = Package(id, export: export);
        Assert.Throws<InvalidDataException>(() => PluginPackages.Install(Root, Archive, hash));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Fact]
    public void RejectsOldSchemaEvenWhenExportsArePresent()
    {
        var hash = Package(schema: 1);
        Assert.Throws<InvalidDataException>(() => PluginPackages.Install(Root, Archive, hash));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Fact]
    public void VerifyRejectsIncorrectDeclarations()
    {
        var hash = Package(export: "memory:incorrect");
        PluginPackages.Install(Root, Archive, hash);
        Assert.Contains("Unexpected plugin exports", Assert.Throws<OrgBindingsValidationException>(
            () => ServerPlugins.Load(Root)).Message);
    }

    [Fact]
    public void RegistryChecksDigestIdentityAndVersionBeforeCommit()
    {
        var hash = Package().ToLowerInvariant();
        var calls = new List<string>();
        void Run(string[] command)
        {
            calls.Add(command[^1]);
            if (command[0] == "manifest")
                File.WriteAllText(command[3], JsonSerializer.Serialize(new
                {
                    artifactType = PluginRegistry.Artifact,
                    layers = new[] { new { mediaType = PluginRegistry.Layer, digest = $"sha256:{hash}", size = new FileInfo(Archive).Length } }
                }));
            else File.Copy(Archive, command[3]);
        }
        PluginManifest Pull(string id, string version, string pin)
            => PluginRegistry.Pull(Root, "localhost:5000/acme", id, version, pin, Run);

        Assert.Throws<InvalidDataException>(() => Pull("sample", "1.0.0", new string('0', 64)));
        Assert.Single(calls);
        Assert.Throws<InvalidDataException>(() => Pull("other", "1.0.0", hash));
        Assert.Throws<InvalidDataException>(() => Pull("sample", "2.0.0", hash));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
        Assert.Equal("sample", Pull("sample", "1.0.0", hash).Id);
        Assert.Equal("localhost:5000/acme/sample:1.0.0", calls[^2]);
        Assert.Equal($"localhost:5000/acme/sample@sha256:{hash}", calls[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingMissingPluginNamesThePlugin(bool existingRoot)
    {
        if (existingRoot) Directory.CreateDirectory(Root);
        var error = new StringWriter();
        Assert.Equal(1, PluginCommands.Run(["remove", "aws", "--plugin-dir", Root], TextWriter.Null, error));
        Assert.Equal("error: Plugin 'aws' is not installed.", error.ToString().Trim());
    }

    [Fact]
    public void LocalCommandsPreserveAssetsAndRefuseReplacement()
    {
        var hash = Package();
        var output = new StringWriter();
        int Run(params string[] args) => PluginCommands.Run([.. args, "--plugin-dir", Root], output, output);
        Assert.Equal(1, Run("install", Archive));
        Assert.Equal(1, Run("install", Archive, "--sha256", new string('0', 64)));
        Assert.False(Directory.Exists(Root));
        Assert.Equal(0, Run("install", Archive, "--sha256", hash.ToLowerInvariant()));
        Assert.Equal(1, Run("install", Archive, "--sha256", hash));
        Assert.Equal(0, Run("list"));
        Assert.Contains("sample\t1.0.0\tAutoOrg.Tests.dll", output.ToString());
        Assert.Equal(42, Assert.Single(File.ReadAllBytes(Path.Combine(Root, "sample/runtimes/linux-x64/native/lib.so"))));
        Assert.Equal(1, Run("remove", "../sample"));
        Assert.Equal(0, Run("remove", "sample"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"runtime":{"Other.dll":{}}}""")]
    public void RejectsMissingRuntimeEntry(string metadata)
    {
        Package(deps: false);
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
        using (var writer = new StreamWriter(zip.CreateEntry("AutoOrg.Tests.deps.json").Open()))
            writer.Write("{\"targets\":{\".NETCoreApp,Version=v10.0\":{\"AutoOrg.Tests/1.0.0\":" + metadata + "}}}");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Archive)));
        Assert.Throws<InvalidDataException>(() => PluginPackages.Install(Root, Archive, hash));
    }

    [Fact]
    public void CanRemoveAndReinstallAfterLosingAnAssembly()
    {
        var hash = Package();
        PluginPackages.Install(Root, Archive, hash);
        File.Delete(Path.Combine(Root, "sample", "AutoOrg.Tests.dll"));
        PluginPackages.Remove(Root, "sample");
        Assert.Equal("sample", PluginPackages.Install(Root, Archive, hash).Id);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("/absolute")]
    [InlineData("C:/outside")]
    [InlineData("sub\\..\\file")]
    [InlineData("CON.dll")]
    [InlineData("Plugin.JSON")]
    public void RejectsUnsafeOrCollidingPaths(string path)
    {
        var hash = Package(extra: path);
        Assert.Throws<InvalidDataException>(() => PluginPackages.Install(Root, Archive, hash));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Theory]
    [InlineData("../escape", 1, "AutoOrg.Tests.dll", true)]
    [InlineData("sample", 2, "AutoOrg.Tests.dll", true)]
    [InlineData("sample", 1, "../AutoOrg.Tests.dll", true)]
    [InlineData("sample", 1, "AutoOrg.Tests.dll", false)]
    public void InvalidMetadataLeavesNoInstallation(string id, int contract, string assembly, bool deps)
    {
        var hash = Package(id, contract, assembly, deps);
        Assert.Throws<InvalidDataException>(() => PluginPackages.Install(Root, Archive, hash));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }
}
