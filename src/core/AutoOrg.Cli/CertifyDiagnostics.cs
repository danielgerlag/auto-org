using AutoOrg.Verify;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoOrg.Cli;

internal static class CertifyDiagnostics
{
    internal const string Schema = "aorg.certify.v1";
    private static readonly Regex Sensitive = new(
        @"(?i)(?:pass(word|wd)|secret|credential|authorization|bearer|token|api[_-]?key|payload|connectionstring|://[^/\s]+@|private.key|cookie|client[_-]?key|sk-[a-z0-9]{10})",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    internal static string Safe(string value)
    {
        var line = value.Split(" stderr:", 2)[0];
        if (Sensitive.IsMatch(line)) return "[redacted]";
        return new string(line.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
    }

    internal static string Target(string? builtin, string? command)
    {
        if (builtin != null) return "--builtin " + builtin;
        return command == "python -m autoorg.tck_adapter" ? "--adapter \"python -m autoorg.tck_adapter\"" : "--adapter \"$AORG_ADAPTER\"";
    }

    internal static CertificationReport Clean(CertificationReport report) => report with
    {
        RuntimeName = Safe(report.RuntimeName),
        Evidence = report.Evidence == null ? null : Safe(report.Evidence),
        Suites = report.Suites.Select(s => s with
        {
            Checks = s.Checks.Select(c => c with { Detail = Safe(c.Detail), Name = Safe(c.Name) }).ToArray()
        }).ToArray()
    };

    internal static bool Unsupported(CertificationCheckResult c) =>
        !c.Passed && (c.Name.StartsWith("Requires ") || c.Detail.Contains("UNSUPPORTED_OP"));

    internal static JsonObject Summary(CertificationReport report, string? builtin, string? command)
    {
        var profile = report.Profile ?? "portable";
        var failures = new JsonArray();
        var all = report.Suites.SelectMany(s => s.Checks).ToArray();
        foreach (var suite in report.Suites)
        {
            foreach (var check in suite.Checks.Where(c => !c.Passed && !c.NotRun))
            {
                var detail = check.Detail;
                var pieces = Regex.Split(detail, ", (?:got|received|observed) ", RegexOptions.IgnoreCase);
                string expected = pieces.Length > 1 ? Regex.Replace(pieces[0], "^Expected ", "") : check.Name;
                string actual = pieces.Length > 1 ? string.Join(", ",pieces.Skip(1)) : detail;
                var target = Target(builtin, command);
                var replay = profile switch
                {
                    "distributed" => "--profile distributed --builtin orleans --faults",
                    "interoperable" => "--profile interoperable --builtin dotnet --adapter \"$AORG_ADAPTER\" --store postgres",
                    _ => (report.Profile is "portable" or "durable" ? $"--profile {profile} " : "") + $"{target} --suite {suite.Number}"
                };
                failures.Add(new JsonObject
                {
                    ["id"] = check.Id, ["suite"] = suite.Number, ["step"] = check.Name, ["expected"] = expected,
                    ["observed"] = actual, ["reproduce"] = $"aorg certify {replay} --verbose"
                });
            }
        }
        return new JsonObject
        {
            ["schema"] = Schema, ["explicitProfile"] = report.Profile != null, ["profile"] = profile, ["suiteCount"] = report.Suites.Count,
            ["failedChecks"] = all.Count(c => !c.NotRun && !c.Passed && !Unsupported(c)),
            ["unsupportedChecks"] = all.Count(Unsupported),
            ["skippedChecks"] = all.Count(c => c.NotRun && !Unsupported(c)),
            ["failures"] = failures
        };
    }

    // Only project bounded selectors from evidence. Executables always come from this invocation.
    internal static async Task<string[]?> ReplayAsync(string[] args, string path, CancellationToken ct)
    {
        JsonObject file;
        try
        {
            if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new ArgumentException("Replay exceeds 16 MiB.");
            file = JsonNode.Parse(await File.ReadAllTextAsync(path, ct), documentOptions:
                new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { throw new ArgumentException("Cannot read replay. Provide a valid JSON evidence object."); }
        if (!args.Any(a => a is "--builtin" or "--adapter"))
            throw new ArgumentException("Select trusted replay targets with --builtin or --adapter.");
        var schema = file["schema"]?.ToString();
        if (schema is null or "aorg.model.v1")
        {
            if (file["digest"] is not JsonValue || file["actions"] is not JsonArray || file["model"] is not JsonValue)
                throw new ArgumentException("Missing model replay digest, model or actions.");
            return null;
        }
        var result = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--replay") { i++; continue; }
            if (args[i] == "--json") { result.Add("--json"); continue; }
            if (args[i] is not ("--builtin" or "--adapter")) throw new ArgumentException("Supply only explicit replay targets and output options.");
            result.Add(args[i]);
            result.Add(args[++i]);
        }
        if (schema == "aorg.compare.v1" && file["seed"] is JsonValue seed && seed.TryGetValue<int>(out var n)
            && n >= 0 && file["case"] is JsonValue index && index.TryGetValue<int>(out var k) && k >= 0
            && file["status"]?.ToString() is "mismatch" or "incomplete")
            return [..result, "--compare", "--seed", n.ToString(), "--case", k.ToString()];
        if (schema == Schema && file["protocolVersion"]?.ToString() == RuntimeCertificationHarness.ProtocolVersion &&
            file["failures"] is JsonArray { Count: > 0 } failures && failures[0] is JsonObject failure &&
            failure["suite"] is JsonValue suite && suite.TryGetValue<int>(out int number) && number is >= 1 and <= 15)
        {
            var profile = file["profile"]?.ToString();
            var id = failure["id"]?.ToString();
            if (profile != "orleans" && !RuntimeCertificationHarness.CheckIds(number).Contains(id) && id != $"{number}.0")
                throw new ArgumentException("Replay check ID does not match its suite.");
            if (profile is "portable" or "durable" or "orleans")
            {
                if (profile == "orleans" && !args.Contains("orleans") || profile != "orleans" && args.Contains("orleans"))
                    throw new ArgumentException("Select a matching replay target.");
                if (profile != "orleans" && file["explicitProfile"]?.ToString() != "false") result.AddRange(["--profile", profile]);
                return [..result, "--suite", number.ToString()];
            }
        }
        throw new ArgumentException("Incompatible replay. Use a TCK 4.0 failed suite, a seeded comparison failure or a model counterexample.");
    }
}
