using AutoOrg.Cli;
using System.Text.Json.Nodes;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
public sealed class BenchmarkTests
{
    private sealed class Clock(int milliseconds) : TimeProvider
    {
        private long tick;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Add(ref tick, milliseconds);
    }

    [Fact]
    public void Nearest_rank_and_empty_measurements()
    {
        var stats = BenchmarkCommand.Summarize(Enumerable.Range(1,100).Select(i => (double)i).Reverse().ToList(),2000);
        Assert.Equal(new BenchmarkCommand.Stats(100,50,50,95,99), stats);
        Assert.Equal(new BenchmarkCommand.Stats(0,null,null,null,null), BenchmarkCommand.Summarize([],0));
    }

    private static async Task<JsonNode> Measure(int delay, params string[] extra)
    {
        var output = new StringWriter();
        Assert.Equal(0, await BenchmarkCommand.RunAsync(["--benchmark","--builtin","dotnet","--json","--warmup","2",
            "--repeat","2","--size","1",..extra],output,default,null,new Clock(delay)));
        return JsonNode.Parse(output.ToString())!;
    }

    [Fact]
    public async Task Controlled_slowdown_and_recovery_do_not_certify()
    {
        var baseline = await Measure(10);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, baseline.ToJsonString());
            var slow = await Measure(20,"--baseline",path);
            var row = slow["measurements"]![0]!;
            Assert.Equal(2,row["submitted"]!.GetValue<int>());
            Assert.Equal(2,row["completed"]!.GetValue<int>());
            Assert.Equal(20,row["recoveryMs"]!.GetValue<double>());
            Assert.Equal(20,row["latency"]!["p95Ms"]!.GetValue<double>());
            Assert.Equal(-50,row["baselinePercent"]!.GetValue<double>(), 5);
            Assert.False(slow["certified"]!.GetValue<bool>());
            Assert.False(baseline["certified"]!.GetValue<bool>());
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("timeout", 1)]
    [InlineData("refuse", 0)]
    public async Task Incomplete_lane_reconciles_submissions(string fault, int timedOut)
    {
        var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../tck_fault.py"));
        var output = new StringWriter();
        Assert.Equal(1, await AorgCliRunner.RunAsync(["certify","--benchmark","--adapter",$"python \"{file}\" {fault} 4.0",
            "--size","1","--repeat","3","--warmup","0","--timeout-ms","2000","--json"],output,TextWriter.Null));
        var row = JsonNode.Parse(output.ToString())!["measurements"]![0]!;
        Assert.Equal(1,row["submitted"]!.GetValue<int>());
        Assert.Equal(0,row["completed"]!.GetValue<int>());
        Assert.Equal(timedOut,row["timedOut"]!.GetValue<int>());
        Assert.Equal(1-timedOut,row["failed"]!.GetValue<int>());
        Assert.Null(row["baselinePercent"]);
    }

    [Fact]
    public async Task Failed_target_is_incomparable()
    {
        var output = new StringWriter();
        Assert.Equal(1, await AorgCliRunner.RunAsync(["certify","--benchmark","--adapter","missing-aorg-bench-peer",
            "--size","1","--repeat","1","--json"],output,TextWriter.Null));
        var doc = JsonNode.Parse(output.ToString())!;
        Assert.False(doc["comparable"]!.GetValue<bool>());
        Assert.Null(doc["measurements"]![0]!["baselinePercent"]);
        Assert.Null(doc["measurements"]![0]!["latency"]!["p50Ms"]);
        Assert.Null(doc["measurements"]![0]!["peakBytes"]);
        Assert.Equal(2, await AorgCliRunner.RunAsync(["certify","--benchmark","--builtin","dotnet","--size","0"],
            TextWriter.Null,TextWriter.Null));
    }
}
