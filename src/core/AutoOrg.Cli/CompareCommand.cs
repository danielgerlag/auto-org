using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal static class CompareCommand
{
    internal const string Usage = "aorg certify --compare <left> <right> [--seed N] [--count N | --seconds N | --case N] [--timeout-ms N]\n"
        + "  Each target: --builtin dotnet or --adapter \"<command>\". Orleans requires grain scheduling and snapshots.";

    internal static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var targets = new List<string?>();
        var options = new Dictionary<string, int>();
        if (args.Count(x => x == "--compare") != 1) throw new ArgumentException(Usage);
        for (int i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--compare") continue;
            var value = args[++i];
            if (name == "--adapter") targets.Add(value);
            else if (name == "--builtin")
            {
                if (value != "dotnet") throw new ArgumentException("Only --builtin dotnet supports comparison. Orleans needs grain scheduling and snapshots.");
                targets.Add(null);
            }
            else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                     || n == 0 && name is not ("--case" or "--seed") || !options.TryAdd(name, n))
                throw new ArgumentException($"Invalid or repeated {name}. {Usage}");
        }
        if (targets.Count != 2 || options.Keys.Count(k => k is "--count" or "--seconds" or "--case") > 1
            || options.ContainsKey("--case") && !options.ContainsKey("--seed")) throw new ArgumentException(Usage);
        var seed = options.TryGetValue("--seed", out var suppliedSeed) ? suppliedSeed : Random.Shared.Next();
        var seconds = options.GetValueOrDefault("--seconds");
        var count = options.GetValueOrDefault("--count", seconds > 0 ? int.MaxValue : 100);
        if (options.ContainsKey("--case")) count = 1;
        int index = options.GetValueOrDefault("--case");
        var timeout = TimeSpan.FromMilliseconds(options.GetValueOrDefault("--timeout-ms", 30000));
        StdioRuntimeTckAdapter Start(string? command) => command == null ? CertificationWorker.Start(timeout)
            : new StdioRuntimeTckAdapter(command, timeout: timeout);
        static string Quote(string s) => OperatingSystem.IsWindows()
            ? "'" + s.Replace("'", "''") + "'" : "'" + s.Replace("'", "'\\''") + "'";
        string Replay() => "aorg certify --compare " + string.Join(" ", targets.Select(t => t == null ? "--builtin dotnet" : "--adapter " + Quote(t)))
            + $" --seed {seed} --case {index} --timeout-ms {timeout.TotalMilliseconds:0}";
        stdout.WriteLine($"Seed {seed}. Comparing {targets[0] ?? "dotnet"} vs {targets[1] ?? "dotnet"}. Orleans excluded: needs grain scheduling and snapshots.");
        var coverage = new SortedDictionary<string, int>(StringComparer.Ordinal);
        try
        {
            await using var left = Start(targets[0]);
            await using var right = Start(targets[1]);
            var runtimes = new HashSet<string>();
            foreach (var adapter in new[] { left, right })
            {
                var hello = await RuntimeCertificationHarness.HelloAsync(adapter, ct);
                runtimes.Add(hello.Runtime);
                if (!hello.Capabilities.Contains("run_scenario"))
                    throw new InvalidDataException($"{hello.Runtime} lacks run_scenario capability");
            }
            async Task<ScenarioDifference?> Compare(ComparisonCase sample)
            {
                var dir = Directory.CreateTempSubdirectory("aorg-compare-");
                try
                {
                    var manifest = sample.Manifest();
                    var request = sample.Request(Path.Combine(dir.FullName, "left"), manifest);
                    var a = await left.InvokeAsync("run_scenario", request, ct);
                    var b = await right.InvokeAsync("run_scenario", sample.Request(Path.Combine(dir.FullName, "right"), manifest), ct);
                    return ScenarioEvidence.Compare(request, a, b, sample.Sidecars != null,
                        runtimes.Contains("autoorg-langgraph/python") && runtimes.Any(r => r.StartsWith("dotnet-maf-runtime/", StringComparison.Ordinal)));
                }
                finally { dir.Delete(true); }
            }
            var watch = Stopwatch.StartNew();
            int completed = 0;
            while (completed < count && (seconds == 0 || completed == 0 || watch.Elapsed.TotalSeconds < seconds))
            {
                ct.ThrowIfCancellationRequested();
                var sample = ComparisonCase.Generate(seed, index);
                if (await Compare(sample) is { } difference)
                {
                    stdout.WriteLine($"Difference in case {index}, step {difference.Step + 1}, {difference.Field}: left {difference.Left}, right {difference.Right}.");
                    stdout.WriteLine($"Replay: {Replay()}");
                    var folder = Directory.CreateTempSubdirectory($"aorg-{seed}-{index}-");
                    sample.Write(folder.FullName);
                    stdout.WriteLine($"Saved: {folder.FullName}");
                    var reduced = await Shrink(sample, difference, Compare, Path.Combine(folder.FullName, "reduced"), stderr, ct);
                    stdout.WriteLine($"Reduced from {sample.Steps.Count} to {reduced.Steps.Count} steps.");
                    return 1;
                }
                coverage[sample.Family] = coverage.GetValueOrDefault(sample.Family) + 1;
                completed++;
                index++;
            }
            stdout.WriteLine($"Agree: {completed} workflows ({watch.Elapsed.TotalMilliseconds / completed:F1} ms/workflow).");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stderr.WriteLine($"Incomplete at case {index}: {ex.Message}\nReplay: {Replay()}");
            return 1;
        }
        finally
        {
            stdout.WriteLine("Coverage: " + System.Text.Json.JsonSerializer.Serialize(coverage));
        }
    }

    internal static async Task<ComparisonCase> Shrink(ComparisonCase sample, ScenarioDifference failure,
        Func<ComparisonCase, Task<ScenarioDifference?>> compare, string folder, TextWriter stderr, CancellationToken ct)
    {
        try
        {
            // Remove a whole pause/resume transaction or none of it; never strand a suspended turn.
            for (int i = sample.Steps.Count - 1; i >= 0 && sample.Steps.Count > 1; i--)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = sample with { Inputs = sample.Inputs.DeepClone().AsObject() };
                int start = sample.AtomicRanges?.GetValueOrDefault(i, i) ?? i;
                // Don't shift a deleted role task's scripted pause onto the next submission.
                if (start < i && candidate.Inputs["roles"] is JsonObject roles)
                    foreach (var role in roles)
                        if (role.Value is JsonArray { Count: > 0 } answers && answers[0]?["pause"] is { } pause
                            && JsonNode.DeepEquals(pause, candidate.Steps[i]!["name"]))
                            answers.RemoveAt(0);
                for (int j = i; j >= start; j--) candidate.Steps.RemoveAt(j);
                i = start;
                if (candidate.Steps.Count > 0 && await compare(candidate) is { } d && d with { Step = failure.Step } == failure)
                    sample = candidate;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stderr.WriteLine($"Reduction stopped; keeping the last validated case: {ex.Message}");
        }
        finally { sample.Write(folder); }
        return sample;
    }
}
