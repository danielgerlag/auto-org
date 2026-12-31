using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

public sealed class BundledZ3Tests
{
    [Fact]
    public async Task ExtractionIsAtomicVersionedAndRepairsDamage()
    {
        var root = OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.GetRandomFileName()))
            : Directory.CreateTempSubdirectory();
        try
        {
            byte[] payload = [1, 2, 3];
            string Extract() => BundledZ3.Extract(new MemoryStream(payload), root.FullName).Executable;
            var paths = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(Extract)));
            var path = Assert.Single(paths.Distinct());
            Assert.Equal(payload, File.ReadAllBytes(path));
            var aliased = Path.Combine(root.FullName, "unused", "..");
            Assert.Equal(path, BundledZ3.Extract(new MemoryStream(payload), aliased).Executable);
            Assert.Single(root.GetFiles("*", SearchOption.AllDirectories));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(path));

            File.Delete(path);
            File.WriteAllText(path, "invalid");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.Equal(payload, File.ReadAllBytes(Extract()));
            Assert.NotEqual(path, BundledZ3.Extract(new MemoryStream([4]), root.FullName).Executable);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RejectsSharedOrRedirectedCacheParents()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var shared = root.CreateSubdirectory("shared");
            File.SetUnixFileMode(shared.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
            var link = Path.Combine(root.FullName, "alias");
            Directory.CreateSymbolicLink(link, root.FullName);
            foreach (var parent in new[] { shared.FullName, link })
                Assert.Throws<IOException>(() => BundledZ3.Extract(new MemoryStream([1]), Path.Combine(parent, "cache")));
        }
        finally { root.Delete(true); }
    }

    [ExternalZ3Fact]
    public void DecisionsCheckContinuousCoverageExclusionAndOverflow()
    {
        using var solver = SmtSession.Start(SmtSolverLocator.Locate(out var reason) ?? throw new Exception(reason));
        bool Check(string type, string rows)
        {
            var spec = AorgParser.Parse($$"""
                org Test version "1.0.0"
                enum Risk { Low, High }
                decision D(x: {{type}}) -> Bool unique {
                  {{rows}}
                }
                """);
            return new DecisionSmt().TryCheck(solver, spec.Decisions.Single(), spec.Enums);
        }

        Assert.False(Check("Judgment", "x.missing < 0 => true  x.missing >= 0 => false"));
        Assert.False(Check("Float", "x <= 1.0 => true  x >= 1.0000000000000002 => false"));
        Assert.Contains("UniversalMutualExclusion", Assert.Throws<SmtSolverException>(() =>
            Check("Float", "x <= 1.0 => true  x >= 1.0000000000000002 => false  x < 0.0 => true")).Message);
        Assert.Contains("x=High", Assert.Throws<SmtSolverException>(() =>
            Check("Risk", "x == Low => true")).Message);
        Assert.Contains("D#1=", Assert.Throws<SmtSolverException>(() =>
            Check("Float", "x < 0.0 => tunable(0.5, 0.4..0.6)  x >= tunable(0.5, 0.4..0.6) => false")).Message);
        Assert.True(Check("Float", "x < 0.1 => true  x >= 0.1 => false"));
        Assert.True(Check("Int", "x == 1 => true  x != 1 => false"));
        Assert.False(Check("Int", "x + 1 > 0 => true  x < 0 => false"));
        Assert.Contains("UniversalCompleteness", Assert.Throws<SmtSolverException>(() =>
            Check("Float", "x < tunable(0.5, 0.4..0.6) => true  x >= 0.5 => false")).Message);
        Assert.Contains("UniversalMutualExclusion", Assert.Throws<SmtSolverException>(() =>
            Check("Float", "x == 0.0 => true  x > 0.0 => false  x < 0.0 => false")).Message);
    }
}
