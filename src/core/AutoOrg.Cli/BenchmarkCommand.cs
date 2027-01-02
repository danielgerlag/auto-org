using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal static class BenchmarkCommand
{
    internal const string Usage = "aorg certify --benchmark <target> [<target>] [--seed N] [--size N] [--repeat N] [--warmup N] [--concurrency N] [--seconds N] [--timeout-ms N] [--baseline result.json] [--json]";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record Stats(int Samples, double? OpsPerSecond, double? P50Ms, double? P95Ms, double? P99Ms);
    internal sealed record Measurement(string Runtime, string? RuntimeVersion, string? Storage, string Status, int Submitted, int Failed, int TimedOut,
        double ElapsedMs, Stats Latency, double? RecoveryMs, double? CpuMs, long? PeakBytes, string? Error)
    {
        public string[] Unavailable => new[] { CpuMs == null ? "cpuMs" : null, PeakBytes == null ? "peakBytes" : null,
            RecoveryMs == null ? "recoveryMs" : null, Latency.Samples == 0 ? "percentiles" : null,
            Latency.OpsPerSecond == null ? "opsPerSecond" : null, RuntimeVersion == null ? "runtimeVersion" : null,
            Storage == null ? "storage" : null }.OfType<string>().ToArray();
        public int Completed => Latency.Samples;
        public double? BaselinePercent { get; set; }
    }

    internal static Stats Summarize(List<double> values, double elapsed)
    {
        values.Sort();
        double? Rank(double p) => values.Count == 0 ? null : values[(int)Math.Ceiling(values.Count * p) - 1];
        return new(values.Count, elapsed > 0 && values.Count > 0 ? values.Count * 1000d / elapsed : null,
            Rank(.5), Rank(.95), Rank(.99));
    }

    internal static double? Delta(Measurement current, Measurement? previous) =>
        current.Status == "measured" && previous?.Status == "measured" && previous.Latency.OpsPerSecond is > 0
            ? 100 * (current.Latency.OpsPerSecond / previous.Latency.OpsPerSecond - 1) : null;

    internal static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken ct,
        EvidenceRun? evidence, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var options = new Dictionary<string,string>();
        var targets = new List<string?>();
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (key is "--benchmark" or "--json") continue;
            var value = args[++i];
            if (key == "--adapter") targets.Add(value);
            else if (key == "--builtin" && value == "dotnet") targets.Add(null);
            else if (key == "--builtin" || !options.TryAdd(key, value)) throw new ArgumentException(Usage);
        }
        int Read(string key, int fallback, int min, int max) => !options.TryGetValue(key, out var raw) ? fallback :
            int.TryParse(raw, out int n) && n >= min && n <= max ? n : throw new ArgumentException($"Expected {key} in {min}..{max}.");
        int seed = Read("--seed",42,0,int.MaxValue), size = Read("--size",4,1,160), repeat = Read("--repeat",3,1,50),
            warmup = Read("--warmup",1,0,10), concurrency = Read("--concurrency",1,1,8),
            seconds = Read("--seconds",120,1,600), timeout = Read("--timeout-ms",30000,1,60000);
        if (targets.Count is not (1 or 2) || args.Count(a => a == "--benchmark") != 1 || concurrency > size * repeat)
            throw new ArgumentException(Usage);
        var setup = new
        {
            os = RuntimeInformation.OSDescription, arch = RuntimeInformation.ProcessArchitecture.ToString(),
            cpu = CpuName(), processors = Environment.ProcessorCount, host = RuntimeInformation.FrameworkDescription,
            storage = "memory", transport = "stdio", generator = ComparisonCase.Generator, seed, size, repeat, warmup, concurrency, seconds, timeout
        };
        var baseline = options.GetValueOrDefault("--baseline");
        Measurement[]? previous = null;
        if (baseline != null)
        {
            try
            {
                var doc = JsonNode.Parse(await File.ReadAllTextAsync(baseline, ct));
                if (doc?["schema"]?.ToString() != "aorg.benchmark.v1") throw new JsonException();
                if (JsonNode.DeepEquals(doc["setup"], JsonSerializer.SerializeToNode(setup,Json)))
                    previous = doc["measurements"]!.Deserialize<Measurement[]>(Json);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new ArgumentException("Expected a readable aorg.benchmark.v1 result as --baseline."); }
        }
        var fixtures = Enumerable.Range(0, size).Select(i => ComparisonCase.Generate(seed,i)).ToArray();
        var manifests = fixtures.Select(f => f.Manifest()).ToArray();
        var rows = new List<Measurement>();
        foreach (var command in targets)
        {
            ct.ThrowIfCancellationRequested();
            var row = await Measure(command);
            if (previous != null && previous.Length == targets.Count && previous[rows.Count]?.Runtime == row.Runtime &&
                row.Storage == "memory" && row.RuntimeVersion != null && previous[rows.Count].Storage == row.Storage &&
                previous[rows.Count].RuntimeVersion == row.RuntimeVersion && previous[rows.Count].Completed == size * repeat &&
                previous[rows.Count].Failed == 0 && previous[rows.Count].TimedOut == 0)
                row.BaselinePercent = Delta(row, previous[rows.Count]);
            rows.Add(row);
        }
        bool success = rows.All(r => r.Status == "measured");
        var replay = $"aorg certify --benchmark {string.Join(" ",targets.Select((t,i) => t == null ? "--builtin dotnet" :
            t == "python -m autoorg.tck_adapter" ? "--adapter \"python -m autoorg.tck_adapter\"" : $"--adapter \"$AORG_TARGET_{i+1}\""))} --seed {seed} --size {size} --repeat {repeat} --warmup {warmup} --concurrency {concurrency} --seconds {seconds} --timeout-ms {timeout}";
        var report = new
        {
            schema = "aorg.benchmark.v1", profile = "benchmark", status = success ? "measured" : "incomplete",
            certified = false, seed, setup, measurements = rows, runtimes = rows.Select(r => r.Runtime), replay,
            comparable = success && rows.Count == 2 && rows.All(r => r.Latency.OpsPerSecond > 0 && r.Storage == "memory" && r.RuntimeVersion != null),
            baselineStatus = baseline == null ? "none" : rows.All(r => r.BaselinePercent.HasValue) ? "matched" : "incomparable"
        };
        evidence?.Capture(report);
        if (args.Contains("--json")) output.WriteLine(JsonSerializer.Serialize(report, Json));
        else
        {
            output.WriteLine($"Benchmark | {report.status} | {JsonSerializer.Serialize(setup, Json)}");
            static string Metric(double? value) => value?.ToString("F2") ?? "n/a";
            foreach (var r in rows)
                output.WriteLine($"{r.Runtime} {r.RuntimeVersion ?? "unknown"} {r.Storage ?? "unknown"} {r.Status} | {r.Completed}/{r.Submitted} samples, {r.Failed} errors, {r.TimedOut} timeouts | {Metric(r.Latency.OpsPerSecond)} ops/s | p50/p95/p99 ms {Metric(r.Latency.P50Ms)}/{Metric(r.Latency.P95Ms)}/{Metric(r.Latency.P99Ms)} | recovery ms {Metric(r.RecoveryMs)} | CPU ms {Metric(r.CpuMs)} | peak bytes {Metric(r.PeakBytes)} | baseline % {Metric(r.BaselinePercent)} {r.Error}");
            output.WriteLine($"Comparable: {report.comparable} | baseline: {report.baselineStatus}\nReplay: {replay}");
        }
        return success ? 0 : 1;

        async Task<Measurement> Measure(string? command)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
            var token = deadline.Token;
            string runtime = "unknown";
            string? runtimeVersion = null, storage = null;
            var workers = new List<StdioRuntimeTckAdapter>();
            var timings = new double?[size * repeat];
            int failed = 0, timedOut = 0, submitted = 0;
            double elapsed = 0;
            double? recovery = null, cpu = null;
            long? peak = null;
            string? error = null;
            var root = Directory.CreateTempSubdirectory("aorg-perf-");
            double Since(long stamp) => clock.GetElapsedTime(stamp).TotalMilliseconds;
            async Task<StdioRuntimeTckAdapter> Start()
            {
                token.ThrowIfCancellationRequested();
                var duration = TimeSpan.FromMilliseconds(timeout);
                var worker = command == null ? CertificationWorker.Start(duration) : new StdioRuntimeTckAdapter(command, timeout: duration);
                workers.Add(worker);
                var response = await worker.InvokeAsync("hello", new JsonObject(), token);
                var hello = RuntimeCertificationHarness.ValidateHello(response);
                var version = response.Result!["runtimeVersion"]?.GetValue<string>();
                var store = response.Result!["scenarioStorage"]?.GetValue<string>();
                if (workers.Count > 1 && (version != runtimeVersion || store != storage))
                    throw new InvalidDataException();
                runtimeVersion = version == null ? null : CertifyDiagnostics.Safe(version);
                storage = store == null ? null : CertifyDiagnostics.Safe(store);
                if (!hello.Capabilities.Contains("run_scenario") || workers.Count > 1 && runtime != CertifyDiagnostics.Safe(hello.Runtime))
                    throw new InvalidDataException();
                runtime = CertifyDiagnostics.Safe(hello.Runtime);
                return worker;
            }
            async Task Invoke(StdioRuntimeTckAdapter worker, int index, string name)
            {
                var sample = fixtures[index];
                var request = sample.Request(Path.Combine(root.FullName,name), manifests[index]);
                var response = await worker.InvokeAsync("run_scenario",request,token);
                ScenarioEvidence.Compare(request,response,response,sample.Sidecars != null);
            }
            async Task Lane(int lane)
            {
                for (int i = lane; i < timings.Length && !token.IsCancellationRequested; i += concurrency)
                {
                    Interlocked.Increment(ref submitted);
                    var stamp = clock.GetTimestamp();
                    try
                    {
                        await Invoke(workers[lane], i % size, $"op-{i}");
                        timings[i] = Since(stamp);
                    }
                    catch (Exception ex)
                    {
                        if (ex is TimeoutException or OperationCanceledException) Interlocked.Increment(ref timedOut);
                        else Interlocked.Increment(ref failed);
                        break;
                    }
                }
            }
            try
            {
                for (int i = 0; i < concurrency; i++)
                {
                    var worker = await Start();
                    for (int j = 0; j < warmup; j++) await Invoke(worker,j % size,$"warm-{i}-{j}");
                }
                var before = workers.Select(w => w.Resources()).ToArray();
                var stamp = clock.GetTimestamp();
                await Task.WhenAll(Enumerable.Range(0,concurrency).Select(Lane));
                elapsed = Since(stamp);
                var after = workers.Select(w => w.Resources()).ToArray();
                if (before.Concat(after).All(s => s.HasValue))
                {
                    cpu = after.Sum(s => s!.Value.CpuMs) - before.Sum(s => s!.Value.CpuMs);
                    peak = after.Max(s => s!.Value.PeakBytes);
                }
                if (submitted != timings.Length || failed + timedOut > 0) error = "Incomplete workload.";
                else
                {
                    var restart = clock.GetTimestamp();
                    await workers[0].InterruptAsync();
                    await Invoke(await Start(),0,"recovery");
                    recovery = Since(restart);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                error = ex is TimeoutException or OperationCanceledException ? "Worker deadline exceeded." : "Worker startup, warm-up or recovery failed.";
            }
            finally
            {
                foreach (var worker in workers) await worker.DisposeAsync();
                root.Delete(true);
            }
            ct.ThrowIfCancellationRequested();
            var stats = Summarize(timings.OfType<double>().ToList(),elapsed);
            return new(runtime, runtimeVersion, storage, error == null ? "measured" : "incomplete", submitted, failed, timedOut, elapsed, stats, recovery, cpu, peak, error);
        }
    }

    private static string? CpuName()
    {
        try
        {
            return OperatingSystem.IsLinux() ? File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name"))?.Split(':').Last().Trim()
                : Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
