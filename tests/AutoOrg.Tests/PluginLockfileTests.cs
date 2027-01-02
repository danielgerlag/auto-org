using AutoOrg.Server;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace AutoOrg.Tests;

public sealed class PluginLockfileTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private string Root => Path.Combine(_temp.FullName, "installed");
    private string Lock => Path.Combine(_temp.FullName, "plugins.lock.json");
    public void Dispose() => _temp.Delete(true);

    private string Package(string id, string? requires = null)
    {
        var path = Path.Combine(_temp.FullName, $"{id}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var stream = zip.CreateEntry("plugin.json").Open())
            JsonSerializer.Serialize(stream, new
            {
                schemaVersion = 2, contractVersion = 1, id, version = "1.2.3",
                entryAssembly = "AutoOrg.Tests.dll", entryType = "Never.Executed",
                exports = new[] { $"memory:{id}" },
                requires = requires == null ? null : new Dictionary<string, string[]> { [$"memory:{id}"] = [requires] }
            });
        zip.CreateEntryFromFile(typeof(PluginLockfileTests).Assembly.Location, "AutoOrg.Tests.dll");
        zip.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, "AutoOrg.Tests.deps.json"), "AutoOrg.Tests.deps.json");
        return path;
    }

    [Fact]
    public void OfflineLockIsDeterministicAndRestoresAnEntireCatalogWithoutExecutingIt()
    {
        var a = Package("first", "memory:second");
        var b = Package("second", "model:vertex");
        var output = new StringWriter();
        Assert.Equal(0, PluginCommands.Run(["lock", "--lock", Lock, b, a], output, output));
        var other = Lock + ".copy";
        PluginLockfile.Create(other, [a, b]);
        Assert.Equal(File.ReadAllBytes(Lock), File.ReadAllBytes(other));
        Assert.Throws<IOException>(() => PluginLockfile.Create(Lock, [a, b]));
        Assert.Equal(0, PluginCommands.Run(["restore", "--lock", Lock, "--plugin-dir", Root], output, output));
        Assert.Equal(["first", "second"], PluginPackages.List(Root).Select(p => p.Id));
        Assert.Throws<InvalidDataException>(() => PluginLockfile.Restore(Root, Lock));
        Assert.Equal(2, PluginPackages.List(Root).Count);
    }

    [Fact]
    public void LateChecksumFailureLeavesNoDirectoryOrPartialInstallation()
    {
        var a = Package("first");
        var b = Package("second");
        PluginLockfile.Create(Lock, [a, b]);
        File.AppendAllText(b, "changed");
        Assert.Contains("SHA-256", Assert.Throws<InvalidDataException>(() => PluginLockfile.Restore(Root, Lock)).Message);
        Assert.Empty(_temp.EnumerateDirectories());
    }

    [Fact]
    public void MissingDependencyBlocksCreationAndRestore()
    {
        var a = Package("first", "memory:second");
        var b = Package("second");
        Assert.Throws<InvalidDataException>(() => PluginLockfile.Create(Lock, [a]));
        Assert.False(File.Exists(Lock));
        PluginLockfile.Create(Lock, [a, b]);
        var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Lock))!;
        doc["plugins"]!.AsArray().RemoveAt(1);
        File.WriteAllText(Lock, doc.ToJsonString());
        Assert.Contains("memory:second", Assert.Throws<InvalidDataException>(() => PluginLockfile.Restore(Root, Lock)).Message);
        Assert.Empty(_temp.EnumerateDirectories());
    }

    [Theory]
    [InlineData("first.zip", "../first.zip")]
    [InlineData("1.2.3", "1.2.4")]
    [InlineData("\"first\"", "\"wrong\"")]
    [InlineData("\"archive\":", "\"registry\": \"host/path\", \"archive\":")]
    public void ChangedIdentityOrAmbiguousSourceCannotPublish(string before, string after)
    {
        PluginLockfile.Create(Lock, [Package("first")]);
        File.WriteAllText(Lock, File.ReadAllText(Lock).Replace(before, after));
        Assert.Throws<InvalidDataException>(() => PluginLockfile.Restore(Root, Lock));
        Assert.Empty(_temp.EnumerateDirectories());
    }

    [Fact]
    public void EveryEntryIsCheckedBeforeContactingARegistry()
    {
        PluginLockfile.Create(Lock, [Package("first"), Package("second")], "localhost:5000/org");
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Lock))!;
        var second = document["plugins"]![1]!;
        var calls = 0;
        void Reject()
        {
            File.WriteAllText(Lock, document.ToJsonString());
            Assert.Throws<InvalidDataException>(() => PluginLockfile.Restore(Root, Lock, _ => calls++));
            Assert.Equal(0, calls);
            Assert.Empty(_temp.EnumerateDirectories());
        }
        second["id"] = "first";
        Reject();
        second["id"] = "second";
        second["sha256"] = "unpinned";
        Reject();
    }

    [Fact]
    public void RegistryLockUsesPinnedRepositoryAndBlobDigest()
    {
        var archive = Package("first");
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive)));
        PluginLockfile.Create(Lock, [archive], "localhost:5000/org");
        var calls = new List<string>();
        void Run(string[] args)
        {
            calls.Add(args[^1]);
            if (args[0] == "manifest")
                File.WriteAllText(args[3], JsonSerializer.Serialize(new
                {
                    artifactType = PluginRegistry.Artifact,
                    layers = new[] { new { mediaType = PluginRegistry.Layer, digest, size = new FileInfo(archive).Length } }
                }));
            else File.Copy(archive, args[3]);
        }

        Assert.Equal("first", Assert.Single(PluginLockfile.Restore(Root, Lock, Run)).Id);
        Assert.Equal(["localhost:5000/org/first:1.2.3", $"localhost:5000/org/first@{digest}"], calls);
    }
}
