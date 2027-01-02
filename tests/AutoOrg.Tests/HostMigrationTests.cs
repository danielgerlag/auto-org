using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public class HostMigrationTests
{
    [Fact]
    public void MafMigrationUsesRegisteredHarnessAndPortableFiles()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AutoOrg.slnx")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var config = OrgBindingsLoader.ParseRaw(File.ReadAllText(
            Path.Combine(root.FullName, "examples", "host-migration", "maf.toml")));
        Assert.Equal("postgres", config.Actors!.Backend);
        var drivers = OrgModelDriverRegistry.CreateAll(new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()));
        var tier = config.ModelTiers["coding"];
        Assert.Equal("copilot_sdk", tier.Provider);
        Assert.Contains(drivers, d => d.Name == tier.Provider);
        Assert.Contains(drivers, d => d.Name == tier.BackendProvider);
        var path = Directory.CreateTempSubdirectory();
        try { Assert.IsType<LocalFileStore>(FileStoreFactory.Create(config.Files, path.FullName)); }
        finally { path.Delete(true); }
        var sqlite = OrgBindingsLoader.Parse("[actors]\nbackend = 'sqlite'");
        var ex = Assert.Throws<NotSupportedException>(() => ActorStateStoreFactory.Create(sqlite.Actors, null));
        Assert.Contains(".NET [actors] backend 'sqlite'", ex.Message);
    }
}
