using AutoOrg.Core;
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
        bool deps = true, string? extra = null, string? export = null, int schema = 2)
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            using (var stream = zip.CreateEntry("plugin.json").Open())
                JsonSerializer.Serialize(stream, new
                {
                    schemaVersion = schema,
                    exports = export is null ? new[] { "messaging:fixture", "messaging:mapping-test" } : new[] { export },
                    entryType = export is null ? null : typeof(CustomMemory).FullName,
                    contractVersion = contract, id, version = "1.0.0", entryAssembly = entry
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

    public sealed class CustomMemory : IAutoOrgPlugin
    {
        public void Register(ServerProviders providers)
            => providers.RegisterMemory("sample_kv", (name, kind, _, _, _) => new InMemoryStoreBackend(name, kind));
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
