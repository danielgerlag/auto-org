using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

/// <summary>
/// A model-checker counterexample packaged for replay against a runtime (<c>*.replay.json</c>).
/// <see cref="SpecPath"/> is absolute in memory and stored relative to the scenario file on disk.
/// </summary>
public sealed record CounterexampleScenario(
    string OrgName,
    string VerifyName,
    string ViolatedProperty,
    string FailureKind,
    IReadOnlyList<VerificationStep> Steps,
    string? SpecPath = null,
    string? SpecSha256 = null,
    string? SpecSource = null,
    int? LoopStartIndex = null,
    IReadOnlyDictionary<string, double>? Tunables = null)
{
    public const string Format = "aorg-counterexample-replay";
    public const int FormatVersion = 1;
    public const string FileSuffix = ".replay.json";

    /// <summary>Steps whose structured <see cref="VerificationStep.Event"/> is missing; such a scenario can't be replayed.</summary>
    public int StepsWithoutEvent => Steps.Count(s => s.Event is null);

    public static CounterexampleScenario FromReport(VerificationReport report, string orgName, string? specPath, string? specSource)
    {
        if (report.Passed || report.CounterexampleTrace is null)
            throw new ArgumentException($"Verify block '{report.VerifyName}' has no counterexample trace.", nameof(report));
        return new CounterexampleScenario(
            orgName,
            report.VerifyName,
            report.ViolatedProperty ?? "",
            report.FailureKind ?? "",
            report.CounterexampleTrace,
            specPath is null ? null : Path.GetFullPath(specPath),
            specSource is null ? null : Sha256(specSource),
            specSource,
            report.LoopStartIndex,
            report.CounterexampleTunables);
    }

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Parses the spec at <see cref="SpecPath"/> when it exists (it may have been fixed since the scenario was written),
    /// otherwise the embedded <see cref="SpecSource"/>. The note says which one was used.
    /// </summary>
    public (OrgSpec Spec, string Note) LoadSpec()
    {
        if (SpecPath is not null && File.Exists(SpecPath))
        {
            var current = Sha256(File.ReadAllText(SpecPath));
            var note = SpecSha256 is null || current == SpecSha256
                ? $"spec {SpecPath} (unchanged since the counterexample was recorded)"
                : $"spec {SpecPath} (changed since the counterexample was recorded)";
            return (AorgParser.ParseFile(SpecPath), note);
        }
        if (SpecSource is not null)
            return (AorgParser.Parse(SpecSource, SpecPath is null ? null : Path.GetDirectoryName(SpecPath)),
                SpecPath is null ? "embedded spec source" : $"embedded spec source ({SpecPath} not found)");
        throw new FileNotFoundException($"Counterexample scenario for '{OrgName}/{VerifyName}' has no spec: '{SpecPath}' does not exist and no source is embedded.");
    }

    public static CounterexampleScenario Load(string path)
    {
        var scenario = FromJson(File.ReadAllText(path));
        if (scenario.SpecPath is { } rel && !Path.IsPathRooted(rel))
            scenario = scenario with { SpecPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, rel)) };
        return scenario;
    }

    public void Save(string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var stored = SpecPath is null ? this : this with { SpecPath = Path.GetRelativePath(dir, SpecPath).Replace('\\', '/') };
        File.WriteAllText(full, stored.ToJson());
    }

    public string ToJson()
    {
        var root = new JsonObject
        {
            ["format"] = Format,
            ["version"] = FormatVersion,
            ["org"] = OrgName,
            ["verify"] = VerifyName,
            ["violatedProperty"] = ViolatedProperty,
            ["failureKind"] = FailureKind,
            ["loopStartIndex"] = LoopStartIndex,
            ["tunables"] = Tunables is { Count: > 0 }
                ? new JsonObject(Tunables.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, JsonValue.Create(kv.Value))))
                : null,
            ["spec"] = new JsonObject
            {
                ["path"] = SpecPath,
                ["sha256"] = SpecSha256,
                ["source"] = SpecSource
            },
            ["steps"] = new JsonArray(Steps.Select(s => (JsonNode)new JsonObject
            {
                ["principal"] = s.Principal,
                ["action"] = s.Action,
                ["state"] = s.StateSummary,
                ["event"] = s.Event is null ? null : TraceEventJson.Write(s.Event)
            }).ToArray())
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public static CounterexampleScenario FromJson(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new FormatException("Empty counterexample scenario.");
        if (root["format"]?.GetValue<string>() != Format)
            throw new FormatException($"Not an aorg counterexample scenario (expected \"format\": \"{Format}\").");
        var version = root["version"]?.GetValue<int>() ?? 0;
        if (version != FormatVersion)
            throw new FormatException($"Unsupported counterexample scenario version {version} (expected {FormatVersion}).");
        var spec = root["spec"] as JsonObject;
        var steps = (root["steps"] as JsonArray ?? []).Select(n =>
        {
            var o = n!.AsObject();
            return new VerificationStep(Str(o, "principal") ?? "", Str(o, "action") ?? "", Str(o, "state") ?? "")
            {
                Event = o["event"] is JsonObject ev ? TraceEventJson.Read(ev) : null
            };
        }).ToList();
        Dictionary<string, double>? tunables = null;
        if (root["tunables"] is JsonObject tunObj && tunObj.Count > 0)
        {
            tunables = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (tk, tv) in tunObj)
                if (tv is not null) tunables[tk] = tv.GetValue<double>();
        }
        return new CounterexampleScenario(
            Str(root, "org") ?? "",
            Str(root, "verify") ?? "",
            Str(root, "violatedProperty") ?? "",
            Str(root, "failureKind") ?? "",
            steps,
            spec is null ? null : Str(spec, "path"),
            spec is null ? null : Str(spec, "sha256"),
            spec is null ? null : Str(spec, "source"),
            root["loopStartIndex"]?.GetValue<int>(),
            tunables);
    }

    internal static string? Str(JsonObject o, string name) => o[name]?.GetValue<string>();
}
