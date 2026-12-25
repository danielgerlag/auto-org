using AutoOrg.Cli;
using Xunit;

namespace AutoOrg.Tests;

public sealed class SkillInstallCommandTests
{
    [Fact]
    public async Task SkillInstall_DefaultsToAgentsDirAndMatchesRepoSkills()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-skill-install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = await AorgCliRunner.RunAsync(["skill", "install", "--dir", tmp], stdout, stderr);
            Assert.Equal(0, exit);
            Assert.Equal("", stderr.ToString());

            var authorDest = Path.Combine(tmp, ".agents", "skills", "auto-org-author", "SKILL.md");
            var implDest = Path.Combine(tmp, ".agents", "skills", "auto-org-implement", "SKILL.md");
            Assert.True(File.Exists(authorDest));
            Assert.True(File.Exists(implDest));
            Assert.Contains("name: auto-org-author", File.ReadAllText(authorDest));
            Assert.Contains("name: auto-org-implement", File.ReadAllText(implDest));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SkillInstall_SupportsTargetsOnlyAndRejectsInvalidFlags()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-skill-targets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = await AorgCliRunner.RunAsync(
                ["skill", "install", "--target", "all", "--only", "author", "--dir", tmp],
                stdout, stderr);
            Assert.Equal(0, exit);

            Assert.True(File.Exists(Path.Combine(tmp, ".agents", "skills", "auto-org-author", "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(tmp, ".github", "skills", "auto-org-author", "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(tmp, ".claude", "skills", "auto-org-author", "SKILL.md")));
            Assert.False(File.Exists(Path.Combine(tmp, ".agents", "skills", "auto-org-implement", "SKILL.md")));

            using var errOut = new StringWriter();
            var badTarget = await AorgCliRunner.RunAsync(["skill", "install", "--target", "bogus", "--dir", tmp], new StringWriter(), errOut);
            Assert.Equal(1, badTarget);
            Assert.Contains("Unknown --target", errOut.ToString());

            var conflict = await AorgCliRunner.RunAsync(["skill", "install", "--global", "--dir", tmp], new StringWriter(), new StringWriter());
            Assert.Equal(1, conflict);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
