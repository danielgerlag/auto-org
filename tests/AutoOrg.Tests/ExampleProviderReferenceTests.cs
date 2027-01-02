using System.Text.RegularExpressions;

namespace AutoOrg.Tests;

public sealed class ExampleProviderReferenceTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Theory]
    [InlineData("Foundry", false)]
    [InlineData("GitHubCopilot", false)]
    [InlineData("CopilotSdk", true)]
    public void OnlySdkHarnessRestoresCopilotCliDependencies(string provider, bool expected)
    {
        var path = Path.Combine(RepoRoot(), "src", "maf", $"AutoOrg.Runtime.{provider}", "obj", "project.assets.json");
        using var assets = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var libraries = assets.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name).ToArray();
        foreach (var dependency in new[] { "GitHub.Copilot.SDK", "Microsoft.Agents.AI.GitHub.Copilot" })
            Assert.Equal(expected, libraries.Any(name => name.StartsWith(dependency + "/", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void ExampleHosts_ReferenceEveryModelProviderPackage()
    {
        var root = RepoRoot();
        var providers = Directory.GetFiles(Path.Combine(root, "src", "maf"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("[assembly: OrgModelDriverFactory("))
            .Select(f => Path.GetFileName(Path.GetDirectoryName(f))!)
            .Distinct()
            .ToList();
        Assert.Contains("AutoOrg.Runtime.Bedrock", providers);

        var shared = File.ReadAllText(Path.Combine(root, "examples", "Directory.Build.targets"));
        foreach (var csproj in Directory.GetFiles(Path.Combine(root, "examples"), "*.csproj", SearchOption.AllDirectories))
        {
            var own = File.ReadAllText(csproj);
            // Plugin libraries are loaded by the examples and must not pull in model providers.
            if (own.Contains("<ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets>"))
            {
                Assert.DoesNotContain("<OutputType>Exe</OutputType>", own);
                Assert.Contains("AutoOrg.Plugin.Abstractions.csproj", own);
                Assert.All(providers, provider => Assert.DoesNotContain(provider + ".csproj", own));
                continue;
            }
            foreach (var provider in providers)
                Assert.True(
                    Regex.IsMatch(shared + own, Regex.Escape(provider) + @"\.csproj"),
                    $"{Path.GetRelativePath(root, csproj)} does not reference {provider}.");
        }
    }
}
