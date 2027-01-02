using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal static class CompareCommand
{
    internal const string Usage = "aorg certify --compare <left> <right> [--seed N] [--count N | --seconds N | --case N] [--timeout-ms N] [--json]\n"
        + "  Each target: --builtin dotnet or --adapter \"<command>\". Orleans requires grain scheduling and snapshots.";

    internal sealed record Result(int Seed, string Limit, int Requested, List<string> Runtimes)
    {
        public string Generator => ComparisonCase.Generator;
        public string? Family { get; set; }
        public bool? Reproduced { get; set; }
        public string Schema => "aorg.compare.v1";
        public bool Certified => false;
        public string? CheckId => Case is null ? null : $"compare.{Seed}.{Case}";
        public string Status { get; set; } = "incomplete";
        public int Completed => Coverage.Values.Sum();
        public SortedDictionary<string, int> Coverage { get; } = new(StringComparer.Ordinal);
        public long ElapsedMs { get; set; }
        public int? Case { get; set; }
        public ScenarioDifference? Difference { get; set; }
        public string? OriginalPath { get; set; }
        public string? ReducedPath { get; set; }
        public int? OriginalSteps { get; set; }
        public int? ReducedSteps { get; set; }
        public string? Error { get; set; }
        public string[] ReplayArgs { get; set; } = [];
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct, bool verbose = false, EvidenceRun? run = null)
    {
        var json = args.Contains("--json");
        if (args.Count(a => a == "--json") > 1) throw new ArgumentException(Usage);
        var targets = new List<string?>();
        var options = new Dictionary<string, int>();
        if (args.Count(x => x == "--compare") != 1) throw new ArgumentException(Usage);
        for (int i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name is "--compare" or "--json") continue;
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
        var limit = options.ContainsKey("--case") ? "case" : seconds > 0 ? "seconds" : "count";
        var result = new Result(seed, limit, limit == "case" ? index : seconds > 0 ? seconds : count, []);
        var watch = Stopwatch.StartNew();
        if (!json) stdout.WriteLine($"Comparison | TCK {RuntimeCertificationHarness.ProtocolVersion} | seed {seed}");
        var exit = await Execute();
        result.ElapsedMs = watch.ElapsedMilliseconds;
        if (result.Error != null) result.Error = CertifyDiagnostics.Safe(result.Error);
        if (result.Difference is { } diff)
        {
            var field = CertifyDiagnostics.Safe(diff.Field);
            result.Difference = diff with
            {
                Field = field,
                Left = field == "[redacted]" ? field : CertifyDiagnostics.Safe(diff.Left),
                Right = field == "[redacted]" ? field : CertifyDiagnostics.Safe(diff.Right)
            };
        }
        for (int i = 0; i < result.Runtimes.Count; i++) result.Runtimes[i] = CertifyDiagnostics.Safe(result.Runtimes[i]);
        var replay = result.Case ?? (limit == "case" ? result.Requested : (int?)null);
        result.ReplayArgs = ["certify", "--compare",
            .. targets.SelectMany((t,i) => t is null ? new[] { "--builtin", "dotnet" } :
                ["--adapter", t == "python -m autoorg.tck_adapter" ? t : i == 0 ? "$AORG_LEFT" : "$AORG_RIGHT"]),
            "--seed", seed.ToString(CultureInfo.InvariantCulture), replay.HasValue ? "--case" : "--count",
            (replay ?? result.Completed).ToString(CultureInfo.InvariantCulture),
            "--timeout-ms", ((int)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture)];
        run?.Capture(result);
        if (json)
            stdout.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        else
        {
            var command = "aorg " + string.Join(" ", result.ReplayArgs.Select((x, i) =>
                i > 0 && result.ReplayArgs[i - 1] == "--adapter" ? x.StartsWith("$AORG_") ? $"\"{x}\"" : Quote(x) : x));
            stdout.WriteLine($"{string.Join(" vs ",result.Runtimes)} | {result.Status} | {result.Completed} completed");
            if (result.Status == "agreement")
                stdout.WriteLine($"Agree: {result.Completed} workflows ({(double)result.ElapsedMs / result.Completed:F1} ms/workflow).");
            else if (result.Status == "mismatch" && result.Difference is { } d)
            {
                stdout.WriteLine($"[{result.CheckId}] Difference in case {result.Case}, step {d.Step}, {d.Field}: left {d.Left}, right {d.Right}.");
                stdout.WriteLine($"Replay: {command}");
                stdout.WriteLine($"Saved: {result.OriginalPath}");
                stdout.WriteLine($"Reduced from {result.OriginalSteps} to {result.ReducedSteps} steps.");
            }
            else stderr.WriteLine($"Incomplete at case {result.Case}: {result.Error}\nReplay: {command}");
            if (verbose) stdout.WriteLine("Coverage: " + JsonSerializer.Serialize(result.Coverage));
        }
        return exit;

        async Task<int> Execute()
        {
            try
            {
                await using var left = Start(targets[0]);
                await using var right = Start(targets[1]);
                var runtimes = result.Runtimes;
                foreach (var adapter in new[] { left, right })
                {
                    var hello = await RuntimeCertificationHarness.HelloAsync(adapter, ct);
                    runtimes.Add(hello.Runtime);
                    if (!hello.Capabilities.Contains("run_scenario"))
                        throw new InvalidDataException($"{hello.Runtime} lacks run_scenario capability");
                }
                async Task<ScenarioDifference?> Compare(ComparisonCase sample, bool replay = false)
                {
                    var dir = Directory.CreateTempSubdirectory("aorg-compare-");
                    try
                    {
                        var manifest = sample.Manifest();
                        var request = sample.Request(Path.Combine(dir.FullName, "left"), manifest);
                        await using var newLeft = replay ? Start(targets[0]) : null;
                        await using var newRight = replay ? Start(targets[1]) : null;
                        if (replay)
                        {
                            var first = await RuntimeCertificationHarness.HelloAsync(newLeft!, ct);
                            var second = await RuntimeCertificationHarness.HelloAsync(newRight!, ct);
                            if (first.Runtime != runtimes[0] || second.Runtime != runtimes[1])
                                throw new InvalidDataException("Replay runtime identity changed");
                        }
                        var a = await (newLeft ?? left).InvokeAsync("run_scenario", request, ct);
                        var b = await (newRight ?? right).InvokeAsync("run_scenario", sample.Request(Path.Combine(dir.FullName, "right"), manifest), ct);
                        return ScenarioEvidence.Compare(request, a, b, sample.Sidecars != null,
                            runtimes.Contains("autoorg-langgraph/python") && runtimes.Any(r => r.StartsWith("dotnet-maf-runtime/", StringComparison.Ordinal)));
                    }
                    finally { dir.Delete(true); }
                }
                watch.Restart();
                int completed = 0;
                while (completed < count && (seconds == 0 || completed == 0 || watch.Elapsed.TotalSeconds < seconds))
                {
                    ct.ThrowIfCancellationRequested();
                    var sample = ComparisonCase.Generate(seed, index);
                    result.Family = sample.Family;
                    if (await Compare(sample) is { } difference)
                    {
                        result.Case = index;
                        result.Difference = difference with { Step = difference.Step + 1 };
                        var folder = Directory.CreateTempSubdirectory($"aorg-{seed}-{index}-");
                        sample.Write(folder.FullName);
                        result.OriginalPath = folder.FullName;
                        result.ReducedPath = Path.Combine(folder.FullName, "reduced");
                        var reduced = await Shrink(sample, difference, candidate => Compare(candidate), result.ReducedPath, stderr, ct);
                        result.OriginalSteps = sample.Steps.Count;
                        result.ReducedSteps = reduced.Steps.Count;
                        var replayed = await Compare(reduced, replay: true);
                        result.Reproduced = replayed != null && replayed with { Step = difference.Step } == difference;
                        result.Status = "mismatch";
                        return 1;
                    }
                    result.Coverage[sample.Family] = result.Coverage.GetValueOrDefault(sample.Family) + 1;
                    completed++;
                    index++;
                }
                if (completed == 0 || completed != result.Completed)
                    throw new InvalidDataException("Missing comparison evidence.");
                result.Status = "agreement";
                return 0;
            }
            catch (Exception ex)
            {
                result.Status = "incomplete";
                result.Case = index;
                result.Error = ex.Message;
                return ct.IsCancellationRequested ? 130 : 1;
            }
        }
    }

    internal static async Task<ComparisonCase> Shrink(ComparisonCase sample, ScenarioDifference failure,
        Func<ComparisonCase, Task<ScenarioDifference?>> compare, string folder, TextWriter stderr, CancellationToken ct)
    {
        try
        {
            async Task TryEdit(Action<JsonObject> edit)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = sample with { Inputs = sample.Inputs.DeepClone().AsObject() };
                edit(candidate.Inputs);
                if (await compare(candidate) is { } d && d with { Step = failure.Step } == failure)
                    sample = candidate;
            }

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
            // Try smaller values as a group so duplicate envelopes stay identical.
            foreach (var field in new[] { "pn", "px", "items", "pk", "value" })
            {
                if (!sample.Steps.Any(s => s?["envelope"]?["payload"]?[field] != null)) continue;
                await TryEdit(input =>
                {
                    foreach (var step in input["steps"]!.AsArray())
                        if (step?["envelope"]?["payload"] is JsonObject payload && payload.ContainsKey(field))
                            payload[field] = field switch { "items" => new JsonArray(), "pk" => "", _ => 0 };
                });
            }
            for (int i = 0; i < sample.Steps.Count; i++)
                if (sample.Steps[i]?["op"]?.ToString() == "advance")
                    await TryEdit(input => input["steps"]![i]!["ms"] = 1);
            foreach (var group in new[] { "tools", "models", "externs" })
                if (sample.Inputs[group] is JsonObject scripts)
                    foreach (var name in scripts.Select(s => s.Key))
                        while (sample.Inputs[group]![name] is JsonArray { Count: > 1 } answers && answers.All(a => a?["pause"] == null))
                        {
                            var previous = sample;
                            await TryEdit(input => input[group]![name]!.AsArray().RemoveAt(answers.Count - 1));
                            if (ReferenceEquals(sample, previous)) break;
                        }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stderr.WriteLine($"Reduction stopped; keeping the last validated case: {CertifyDiagnostics.Safe(ex.Message)}");
        }
        finally { sample.Write(folder); }
        return sample;
    }
}
