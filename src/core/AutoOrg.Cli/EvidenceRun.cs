using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

// Leave the initial incomplete manifest in place even if the worker or CLI is killed.
internal sealed class EvidenceRun
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly string directory;
    private readonly string[] arguments;
    private JsonObject? detail;
    private readonly List<string> links = [];
    internal string ProviderDirectory => Path.Combine(directory, "provider");

    internal EvidenceRun(string root, string[] args)
    {
        arguments = args;
        directory = Directory.CreateDirectory(Path.Combine(root, $"run-{Guid.NewGuid():N}")).FullName;
        Publish("interrupted", false, false, [], []);
    }

    internal void Capture(object result) => detail = JsonSerializer.SerializeToNode(result, Json)!.AsObject();

    internal void Interop(string output, int exit) => Capture(new
    {
        profile = "interoperable", passed = exit == 0,
        operations = output.Split('\n').Where(l => l.StartsWith("PASS ")).Select(CertifyDiagnostics.Safe)
    });

    private string? Option(string key) => Array.IndexOf(arguments, key) is int i && i >= 0 ? arguments[i+1] : null;

    private void Relocate(string field, string name)
    {
        if (detail?[field] is not JsonValue value) return;
        var source = value.GetValue<string>();
        if (File.Exists(source))
        {
            File.Copy(source, Path.Combine(directory, name));
            links.Add(name);
        }
        else
        {
            var destination = Directory.CreateDirectory(Path.Combine(directory, name));
            foreach (var path in Directory.EnumerateFiles(source))
            {
                File.Copy(path, Path.Combine(destination.FullName, Path.GetFileName(path)));
                links.Add($"{name}/{Path.GetFileName(path)}");
            }
        }
        detail[field] = name;
    }

    internal void Finish(int exit)
    {
        if (exit == 130) return;
        if (detail == null)
        {
            Publish("incomplete", false, false, [], []);
            return;
        }
        Relocate("originalPath", "original");
        Relocate("reducedPath", "reduced");
        Relocate("counterexample", "counterexample.json");
        if (Directory.Exists(ProviderDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(ProviderDirectory, "*", SearchOption.AllDirectories))
            {
                if (Path.GetExtension(path) == ".log") { File.Delete(path); continue; }
                links.Add(Path.GetRelativePath(directory, path).Replace('\\','/'));
            }
            detail["evidence"] = "provider";
        }
        var checks = new JsonArray();
        void Check(string id, string state) => checks.Add(new JsonObject { ["id"] = id, ["status"] = state });
        if (detail["suites"] is JsonArray suites)
            foreach (var suite in suites)
                foreach (var c in suite!["checks"]!.AsArray())
                    Check(c!["id"]!.ToString(), c["passed"]!.GetValue<bool>() ? "passed" :
                        c["name"]!.ToString().StartsWith("Requires ") || c["detail"]!.ToString().Contains("UNSUPPORTED_OP") ? "unsupported" :
                        c["notRun"]!.GetValue<bool>() ? "notRun" : "failed");
        else if (detail["measurements"] is JsonArray measurements)
        {
            for (int i = 0; i < measurements.Count; i++)
                Check($"target.{i+1}", measurements[i]!["status"]!.ToString() == "measured" ? "passed" : "failed");
        }
        else if (detail["operations"] is JsonArray ops)
            for (int i = 0; i < 6; i++) Check($"I{i+1}", i < ops.Count ? "passed" : "notRun");
        else
        {
            int passed = detail["completed"]?.GetValue<int>() ?? 0;
            int total = detail["required"]?.GetValue<int>() ?? passed + (exit == 0 ? 0 : 1);
            for (int i = 0; i < total; i++)
                Check($"case.{i}", i < passed ? "passed" : i == passed && detail["status"]?.ToString() is "mismatch" or "violation" ? "failed" : "notRun");
        }
        var status = detail["status"]?.ToString() ?? detail["verdict"]?.ToString() ?? (exit == 0 ? "passed" : "incomplete");
        var complete = checks.Count > 0 && !checks.Any(c => c!["status"]!.ToString() is "notRun" or "unsupported")
            && status is not ("incomplete" or "harness-error" or "unavailable");
        File.WriteAllText(Path.Combine(directory,"result.json"),detail.ToJsonString(Json));
        links.Add("result.json");
        Publish(status, complete, complete && exit == 0 && detail["certified"]?.GetValue<bool>() == true, checks, links);
    }

    private void Publish(string status, bool complete, bool certified, JsonArray checks, List<string> files)
    {
        var version = typeof(EvidenceRun).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var targets = new List<string>();
        for (int i = 0; i < arguments.Length; i++)
            if (arguments[i] is "--adapter" or "--builtin")
                targets.Add(arguments[i] == "--adapter" ? "external" : CertifyDiagnostics.Safe(arguments[i+1]));
        var manifest = new
        {
            schema = "aorg.evidence.v1", toolVersion = version, protocol = RuntimeCertificationHarness.ProtocolVersion,
            revision = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? version?.Split('+').ElementAtOrDefault(1),
            profile = detail?["profile"]?.ToString() ?? Option("--profile") ?? (arguments.Contains("--interop") ? "interoperable" :
                arguments.Contains("--benchmark") ? "benchmark" : arguments.Contains("--compare") ? "comparison" : arguments.Contains("--model") ? "model" : "portable"),
            targets = detail?["runtimes"] ?? detail?["runtimeName"] ?? detail?["runtime"] ?? JsonSerializer.SerializeToNode(targets),
            limit = detail?["limit"], requested = detail?["requested"], suite = Option("--suite"), model = detail?["model"], seed = detail?["seed"], coverage = detail?["coverage"],
            replay = detail?["replayArgs"] ?? detail?["replay"] as JsonValue ?? (detail?["failures"] as JsonArray)?.FirstOrDefault()?["reproduce"] ?? JsonValue.Create("Select trusted targets and replay result.json or rerun the recorded profile"),
            elapsedMs = clock.ElapsedMilliseconds, complete, certified, status, checks, files,
            counts = new[] { "passed","failed","notRun","unsupported" }.ToDictionary(k => k, k => checks.Count(c => c!["status"]!.ToString() == k))
        };
        var temp = Path.Combine(directory,"manifest.tmp");
        File.WriteAllText(temp,JsonSerializer.Serialize(manifest, Json));
        File.Move(temp,Path.Combine(directory,"manifest.json"),true);
    }
}
