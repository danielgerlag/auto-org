using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ModelCertificationTests
{
    [Fact]
    public void DeliveryRequiresOrderAndStableDistinctOperationIds()
    {
        var history = new ModelCommand.History("ordered-tool-delivery", ["lose", "queue", "retry"],
            ["A", "held", "held", "A", "B", "clear"]);
        Assert.Null(ModelCommand.Check(history, history.Events, ["1", "1", "2"]));
        Assert.NotNull(ModelCommand.Check(history, history.Events, ["1", "2", "3"]));
        Assert.NotNull(ModelCommand.Check(history, history.Events, ["1", "1", "1"]));
        Assert.NotNull(ModelCommand.Check(history, history.Events, ["1", "1"]));
        Assert.Contains("Event 3", ModelCommand.Check(history, ["A", "held", "B", "held"], ["1", "2"]));
    }

    [Fact]
    public void DetectsStaleSnapshotAndDuplicateEvenWithCorrectFinalValue()
    {
        var history = new ModelCommand.History("reentrant-upgrade", ["resume", "replay"], ["total=12:1", "total=12:1"]);
        Assert.NotNull(ModelCommand.Check(history, ["total=7:1", "total=12:1"], []));
        Assert.NotNull(ModelCommand.Check(history, ["total=12:1", "total=12:2"], []));
        Assert.NotNull(ModelCommand.Check(history, ["total=12:1"], []));
        Assert.NotNull(ModelCommand.Check(history, [..history.Events, "duplicate"], []));
    }

    private static async Task<JsonNode> Run(int code, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int actual = await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet", "--json", ..args], stdout, stderr);
        Assert.True(actual == code, $"{actual}: {stdout} {stderr}");
        return JsonNode.Parse(stdout.ToString())!;
    }

    [Fact]
    public async Task AllProfilesAreRequiredEvenWhenTheBoundExcludesThem()
    {
        var report = await Run(1, "--model", "all", "--depth", "1");
        Assert.Equal("incomplete", report["status"]!.ToString());
        Assert.Equal(0, report["completed"]!.GetValue<int>());
        var profiles = report["profiles"]!.AsArray().ToDictionary(
            p => p!["model"]!.GetValue<string>(), p => p!["required"]!.GetValue<int>());
        Assert.Equal(8, profiles.Count);
        Assert.Equal(8, profiles["ordered-tool-delivery"]);
        Assert.Equal(2, profiles["reentrant-upgrade"]);
        Assert.Equal(10, profiles["concurrent-turns"]);
        Assert.Equal(3, profiles["crash-recovery"]);
        Assert.Equal(4, profiles["reminder"]);
        Assert.Equal(2, profiles["stash-replay"]);
        Assert.Equal(2, profiles["distributed-budget"]);
        Assert.Equal(2, profiles["role-decisions"]);
    }

    [Fact]
    public async Task InterleavingsCoverBothWinnersAndSequentialExecution()
    {
        var report = await Run(0, "--model", "concurrent-turns");
        var histories = report["evidence"]!.AsArray();
        var schedules = histories.Select(h => string.Join(" ", h!["actions"]!.AsArray().Select(a => a!.ToString()))).ToHashSet();
        Assert.Equal(10, schedules.Count);
        foreach (var (first, second) in new[] { ("left", "right"), ("right", "left") })
        {
            Assert.Contains($"distinct {first} finish{first} {second} finish{second}", schedules);
            foreach (var kind in new[] { "distinct", "copies" })
            {
                Assert.Contains($"{kind} {first} {second} finish{first} finish{second}", schedules);
                Assert.Contains($"{kind} {first} {second} finish{second} finish{first}", schedules);
            }
        }
    }

    [Fact]
    public async Task DepthCutoffCannotPass()
    {
        var report = await Run(1, "--model", "ordered-tool-delivery", "--depth", "3");
        Assert.Equal("incomplete", report["status"]!.ToString());
        Assert.Equal(4, report["completed"]!.GetValue<int>());
        Assert.False(report["passed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ReplayUsesEmbeddedOracleAndRejectsForeignModel()
    {
        var report = await Run(0, "--model", "reentrant-upgrade");
        Assert.Equal(2, report["completed"]!.GetValue<int>());
        Assert.False(report["certified"]!.GetValue<bool>());
        var path = Path.GetTempFileName();
        try
        {
            var sample = new { digest = report["digest"], model = report["model"],
                actions = report["evidence"]![0]!["actions"], expected = new[] { "wrong" } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(sample));
            var replay = await Run(0, "--replay", path);
            Assert.True(replay["replay"]!.GetValue<bool>());
            Assert.Equal(1, replay["completed"]!.GetValue<int>());
            await File.WriteAllTextAsync(path, "{}");
            Assert.Equal(2, await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet", "--replay", path],
                TextWriter.Null, TextWriter.Null));
        }
        finally { File.Delete(path); }
    }
}
