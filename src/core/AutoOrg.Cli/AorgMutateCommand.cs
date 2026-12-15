using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

/// <summary>`aorg mutate` — spec mutation testing (do the invariants and bounds have teeth?).</summary>
internal static class AorgMutateCommand
{
    private const string Usage = "Usage: aorg mutate <spec.aorg> [--verify <Name>] [--operators <op,op,...>] [--max-mutants N] [--max-states N] [--json] [--allow-survivors]";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et)
    {
        if (args.Length < 1 || args[0].StartsWith("--", StringComparison.Ordinal)) { stderr.WriteLine(Usage); return 1; }
        var spec = AorgParser.ParseFile(args[0]);
        bool asJson = args.Contains("--json");
        bool allowSurvivors = args.Contains("--allow-survivors");

        HashSet<string>? ops = null;
        if (Opt(args, "--operators") is { } opsRaw)
        {
            ops = opsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            var unknown = ops.Except(SpecMutator.AllOperators).ToList();
            if (unknown.Count > 0)
            {
                stderr.WriteLine($"Unknown mutation operator(s): {string.Join(", ", unknown)}. Available: {string.Join(", ", SpecMutator.AllOperators)}");
                return 1;
            }
        }
        HashSet<string>? verifies = Opt(args, "--verify") is { } vn ? [vn] : null;
        if (verifies is not null && !spec.Verifications.Any(v => verifies.Contains(v.Name)))
        {
            stderr.WriteLine($"No verify block named '{string.Join(", ", verifies)}' in {spec.Name}.");
            return 1;
        }
        var options = new MutationOptions(
            Operators: ops,
            VerifyNames: verifies,
            MaxStates: int.TryParse(Opt(args, "--max-states"), out var ms) ? ms : 50_000,
            MaxMutants: int.TryParse(Opt(args, "--max-mutants"), out var mm) ? mm : int.MaxValue);

        if (!asJson)
        {
            var count = SpecMutator.Generate(spec, ops).Count;
            var targets = string.Join(", ", spec.Verifications.Where(v => verifies is null || verifies.Contains(v.Name)).Select(v => v.Name));
            stdout.WriteLine($"{t.Cyan("[MUTATE]")} {t.Bold(spec.Name)}: {Math.Min(count, options.MaxMutants)} mutants against verify {targets}");
        }

        var report = MutationTester.Run(spec, options);

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                spec = spec.Name,
                baselinePassed = report.BaselinePassed,
                baselineFailure = report.BaselineFailure,
                score = report.Score,
                killed = report.Killed,
                survived = report.Survived,
                inconclusive = report.Inconclusive,
                elapsedMs = report.ElapsedMs,
                mutants = report.Outcomes.Select(o => new
                {
                    id = o.Mutant.Id,
                    @operator = o.Mutant.Operator,
                    context = o.Mutant.Context,
                    original = o.Mutant.Original,
                    mutated = o.Mutant.Mutated,
                    location = o.Mutant.Location,
                    status = o.Status,
                    killedBy = o.KilledBy,
                    detail = o.Detail,
                    hint = o.Hint
                })
            }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }

        if (!report.BaselinePassed)
        {
            stderr.WriteLine($"{et.Fail("FAIL:")} the unmutated spec does not verify ({report.BaselineFailure}). Run `aorg verify` and fix it first.");
            return 1;
        }

        if (!asJson)
        {
            foreach (var o in report.Outcomes)
            {
                var where = CounterexampleRenderer.Where(o.Mutant.Location);
                var loc = where.Length > 0 ? t.Dim($"  ({where})") : "";
                var what = $"#{o.Mutant.Id} {t.Bold(o.Mutant.Operator)} {o.Mutant.Context}: `{o.Mutant.Original}` → `{o.Mutant.Mutated}`";
                switch (o.Status)
                {
                    case "killed":
                        stdout.WriteLine($"  {t.Green("✓ killed  ")} {what} {t.Dim($"by {o.KilledBy}")}{loc}");
                        break;
                    case "survived":
                        stdout.WriteLine($"  {t.BoldRed("✗ SURVIVED")} {what}{loc}");
                        if (o.Hint is not null) stdout.WriteLine($"      {t.Dim("hint: " + o.Hint)}");
                        break;
                    default:
                        stdout.WriteLine($"  {t.Yellow($"? {o.Status,-9}")}{what} {t.Dim(o.Detail ?? "")}{loc}");
                        break;
                }
            }
            var scoreText = $"{report.Score}% ({report.Killed} killed, {report.Survived} survived, {report.Inconclusive} inconclusive) in {report.ElapsedMs}ms";
            stdout.WriteLine($"{t.Cyan("[SCORE]")}  {(report.Survived == 0 ? t.Pass(scoreText) : t.Warn(scoreText))}");
        }

        if (report.Survived > 0 && !allowSurvivors)
        {
            if (!asJson)
                stderr.WriteLine($"{et.Fail("FAIL:")} {report.Survived} mutant(s) survived: the verify blocks cannot distinguish them from the original spec.");
            return 1;
        }
        return 0;
    }

    private static string? Opt(string[] args, string flag)
    {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
