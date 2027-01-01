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
        bool deps = true, string? extra = null)
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            using (var stream = zip.CreateEntry("plugin.json").Open())
                JsonSerializer.Serialize(stream, new
                {
                    schemaVersion = 1, contractVersion = contract, id, version = "1.0.0", entryAssembly = entry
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
