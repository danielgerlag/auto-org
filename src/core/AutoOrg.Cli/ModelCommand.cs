using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal static class ModelCommand
{
    internal const string Usage = "aorg certify (--builtin dotnet|orleans | --adapter <command>) "
        + "(--model ordered-tool-delivery|reentrant-upgrade [--depth N] | --replay <file>) [--timeout-ms N] [--json]";

    internal sealed record History(string Model, string[] Actions, string[] Events);
    private sealed record Profile(string Digest, int States, History[] Histories);
    private sealed record Replay(string Digest, string Model, string[] Actions);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string? Check(History history, string[] events, string[] ids)
    {
        // These profiles have deterministic observable projections. Hidden host
        // scheduling steps are unconstrained between the recorded barriers.
        var keys = new Dictionary<string, string>();
        int attempt = 0;
        for (int i = 0; i < Math.Max(events.Length, history.Events.Length); i++)
        {
            var expected = history.Events.ElementAtOrDefault(i);
            var actual = events.ElementAtOrDefault(i);
            if (expected != actual)
                return $"Event {i + 1} expected {expected ?? "end"}, observed {actual ?? "end"}";
            if (actual is not ("A" or "B")) continue;
            var id = ids.ElementAtOrDefault(attempt++);
            if (string.IsNullOrWhiteSpace(id)) return $"Missing operation ID at event {i + 1}";
            if (keys.TryGetValue(actual, out var previous) ? previous != id : keys.ContainsValue(id))
                return $"Changed or reused operation ID at event {i + 1}";
            keys[actual] = id;
        }
        return ids.Length == attempt ? null : "Unexpected operation IDs";
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter stdout, CancellationToken ct)
    {
        var options = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (!options.TryAdd(name, name == "--json" ? "" : args[++i])) throw new ArgumentException(Usage);
        }
        int Positive(string key, int fallback) => !options.TryGetValue(key, out var s) ? fallback
            : int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n
            : throw new ArgumentException(Usage);
        int depth = Positive("--depth", 5);
        var timeout = TimeSpan.FromMilliseconds(Positive("--timeout-ms", 60000));
        var builtin = options.GetValueOrDefault("--builtin");
        var command = options.GetValueOrDefault("--adapter");
        var model = options.GetValueOrDefault("--model");
        var replay = options.GetValueOrDefault("--replay");
        if ((builtin == null) == (command == null) || builtin is not (null or "dotnet" or "orleans")
            || (model == null) == (replay == null) || replay != null && options.ContainsKey("--depth"))
            throw new ArgumentException(Usage);

        using var stream = typeof(ModelCommand).Assembly.GetManifestResourceStream("RuntimeCompliance.json")!;
        var profile = JsonSerializer.Deserialize<Profile>(stream, Json)!;
        History[] required;
        if (replay != null)
        {
            // Replay only selects a known input schedule. Never trust a file's
            // expected events, command line, or bundle as a test oracle.
            Replay? saved;
            try { saved = JsonSerializer.Deserialize<Replay>(await File.ReadAllTextAsync(replay, ct), Json); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            { throw new ArgumentException($"Cannot read replay. {ex.Message}"); }
            if (saved?.Digest != profile.Digest || saved.Actions == null)
                throw new ArgumentException("Invalid replay or model digest mismatch.");
            model = saved.Model;
            required = profile.Histories.Where(h => h.Model == model && h.Actions.SequenceEqual(saved.Actions)).ToArray();
        }
        else required = profile.Histories.Where(h => h.Model == model).OrderBy(h => h.Actions.Length).ToArray();
        if (required.Length == 0) throw new ArgumentException(Usage);

        var evidence = new List<object>();
        string runtime = builtin ?? "external";
        int completed = 0;
        static object Coverage(IEnumerable<History> histories) => new
        {
            actions = histories.SelectMany(h => h.Actions).Distinct().Order(StringComparer.Ordinal).ToArray(),
            pairs = histories.SelectMany(h => h.Actions.Zip(h.Actions.Skip(1), (a, b) => $"{a} {b}"))
                .Distinct().Order(StringComparer.Ordinal).ToArray()
        };
        int Report(string status, string? error = null, string? path = null)
        {
            bool passed = status == "bounded-pass";
            var report = new { status, passed, certified = false, runtime, model, profile.Digest,
                modelStates = profile.States, depth, replay = replay != null, required = required.Length,
                completed, coverage = new { required = Coverage(required), passed = Coverage(required.Take(completed)) },
                evidence, error, counterexample = path };
            stdout.WriteLine(options.ContainsKey("--json") ? JsonSerializer.Serialize(report, Json)
                : $"{model} on {runtime}: {status} ({completed}/{required.Length} histories, depth {depth})"
                + (error == null ? "" : $"\n{error}") + (path == null ? "" : $"\nCounterexample: {path}"));
            return passed ? 0 : 1;
        }

        try
        {
            await using var adapter = builtin switch
            {
                "dotnet" => CertificationWorker.Start(timeout),
                "orleans" => AorgCliRunner.OrleansAdapter(timeout),
                _ => new StdioRuntimeTckAdapter(command!, timeout: timeout)
            };
            if (builtin != "orleans")
            {
                var hello = await RuntimeCertificationHarness.HelloAsync(adapter, ct);
                runtime = hello.Runtime;
                if (!hello.Capabilities.Contains("run_model")) return Report("incomplete", "Missing run_model capability");
            }
            JsonObject Manifest(string source) => new ComparisonCase(source, "", new JsonObject()).Manifest();
            var request = new JsonObject { ["model"] = model, ["protocol"] = RuntimeCertificationHarness.ProtocolVersion };
            if (command != null)
            {
                request["bundle"] = Manifest(model == "reentrant-upgrade" ? ActorModelSources.BeforeModel : ActorModelSources.OrderedModel);
                if (model == "reentrant-upgrade") request["nextBundle"] = Manifest(ActorModelSources.AfterModel);
            }
            foreach (var history in required)
            {
                if (history.Actions.Length > depth) return Report("incomplete", "Depth excludes a required schedule");
                request["actions"] = JsonSerializer.SerializeToNode(history.Actions);
                var response = await adapter.InvokeAsync("run_model", request.DeepClone().AsObject(), ct);
                if (!response.Ok) return Report("incomplete", response.Describe());
                string[] Read(string name) => response.Result?[name]?.AsArray()
                    .Select(v => v!.GetValue<string>()).ToArray() ?? throw new InvalidDataException($"Missing {name}");
                var events = Read("events");
                var ids = Read("ids");
                var error = Check(history, events, ids);
                evidence.Add(new { history.Actions, events, ids, error });
                if (error != null)
                {
                    var path = Path.Combine(Directory.CreateTempSubdirectory("aorg-model-").FullName, "counterexample.json");
                    var trace = new { profile.Digest, model, history.Actions, expected = history.Events, events, ids, runtime, error };
                    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(trace, Json), ct);
                    return Report("violation", error, path);
                }
                completed++;
            }
            return Report("bounded-pass");
        }
        catch (TimeoutException ex) { return Report("incomplete", ex.Message); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Report("harness-error", ex.Message); }
    }
}
