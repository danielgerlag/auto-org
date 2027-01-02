using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class CrashCertificationTests
{
    [Theory]
    [InlineData("precommit", "killed 0:0:0:0 A 1:1:0:1 1:1:0:1")]
    [InlineData("postcommit", "killed 1:1:1:0 A 1:1:0:1 1:1:0:1")]
    [InlineData("postapply", "A killed 1:1:1:1 A 1:1:0:1 1:1:0:1")]
    public async Task RestartsFromDurableRecordAndDeduplicatesCommandAndWrite(string point, string expected)
    {
        var request = new JsonObject
        {
            ["model"] = "crash-recovery",
            ["protocol"] = RuntimeCertificationHarness.ProtocolVersion,
            ["actions"] = new JsonArray(point, "restart", "redeliver", "duplicate")
        };
        var result = await CrashProbe.RunAsync("dotnet", null, request, TimeSpan.FromSeconds(30), default);
        Assert.Equal(expected.Split(' '), result["events"]!.AsArray().Select(v => v!.GetValue<string>()));
        var ids = result["ids"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
        Assert.Equal(point == "postapply" ? 2 : 1, ids.Length);
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(ids.Distinct())));
    }

    [Fact]
    public async Task NoWorkerCanRunAPartialCrashSchedule()
    {
        var request = new JsonObject { ["actions"] = new JsonArray("postapply", "restart") };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CrashProbe.RunAsync("dotnet", null, request, TimeSpan.FromSeconds(30), default));
    }
}
