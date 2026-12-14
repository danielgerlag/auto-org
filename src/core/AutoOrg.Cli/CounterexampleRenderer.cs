using System.Text.Json;
using System.Text.Json.Serialization;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

/// <summary>Terminal rendering of `.aorg`-level counterexample traces (BFS or TLC) with guards and per-step state diffs.</summary>
internal static class CounterexampleRenderer
{
    public static string Where(SourceSpan? span) => span is null
        ? ""
        : span.File is null ? $"line {span.Line}" : $"{Path.GetFileName(span.File)}:{span.Line}";

    public static void Render(TextWriter w, CliTheme t, IReadOnlyList<VerificationStep> steps, ViolationExplanation? why, int? loopStart = null)
    {
        if (why is not null)
        {
            var binds = why.Bindings.Count == 0 ? "" : t.Dim($"  [{string.Join(", ", why.Bindings.Select(kv => $"{kv.Key}={kv.Value}"))}]");
            var who = why.Instance is null ? "" : $"{t.Bold(why.Instance)} ";
            var loc = why.Location is null ? "" : t.Dim($"  ({Where(why.Location)})");
            w.WriteLine($"  {who}violates {why.Expression}{binds}{loc}");
        }
        if (steps.Count == 0)
        {
            w.WriteLine(t.Dim("  (violated in the initial state)"));
            return;
        }
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            if (i == loopStart)
                w.WriteLine($"  {t.Dim($"-- loop: steps {i + 1}-{steps.Count} repeat forever --")}");
            var loc = s.Location is null ? "" : t.Dim($"  ({Where(s.Location)})");
            w.WriteLine($"  {t.Dim($"Step {i + 1}:")} [{t.Yellow(s.Principal)}] {s.Action}{loc}");
            foreach (var g in s.Guards ?? [])
            {
                var mark = g.Kind == "if" ? t.Cyan(g.Passed ? "→" : "↳") : g.Passed ? t.Green("✓") : t.Red("✗");
                var verdict = g.Kind == "if" ? t.Dim(g.Passed ? " (then)" : " (else)") : g.Passed ? "" : t.Red(" BLOCKED");
                var binds = g.Bindings.Count == 0 ? "" : t.Dim($"  [{string.Join(", ", g.Bindings.Select(kv => $"{kv.Key}={kv.Value}"))}]");
                var gloc = g.Location is null ? "" : t.Dim($"  ({Where(g.Location)})");
                w.WriteLine($"      {mark} {g.Kind} {g.Expression}{verdict}{binds}{gloc}");
            }
            foreach (var c in s.Changes ?? [])
            {
                var line = c.Kind switch
                {
                    "added" => t.Green($"+ {c.Path} = {c.After}"),
                    "removed" => t.Red($"- {c.Path} = {c.Before}"),
                    _ => $"{t.Yellow("~")} {c.Path}: {t.Dim(c.Before ?? "")} -> {t.Bold(c.After ?? "")}"
                };
                w.WriteLine($"      {line}");
            }
        }
        if (loopStart is not null)
            w.WriteLine($"  {t.Dim($"-- back to the state before step {loopStart + 1} --")}");
    }

    public static void WriteTraceJson(string path, VerificationReport report, ViolationExplanation? why, TraceState? initialState)
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(new { report, initialState, violation = why }, opts));
    }
}
