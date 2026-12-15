using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

/// <summary>`aorg mutate` — spec mutation testing (do the invariants and bounds have teeth?).</summary>
internal static class AorgMutateCommand
{
    private const string Usage = "Usage: aorg mutate <spec.aorg> [--verify <Name>] [--operators <op,op,...>] [--max-mutants N] [--max-states N] [--json] [--allow-survivors]";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et, bool verifying = false)
    {
        if (args.Length < 1 || args[0].StartsWith("--", StringComparison.Ordinal)) { stderr.WriteLine(Usage); return 1; }
        var spec = AorgParser.ParseFile(args[0]);
        bool asJson = args.Contains("--json");
        bool allowSurvivors = args.Contains("--allow-survivors");

        foreach (var flag in new[] { "--max-states", "--max-mutants" })
        {
            if (args.Contains(flag) && (!int.TryParse(Opt(args, flag), out var value) || value <= 0))
            {
                stderr.WriteLine($"{flag} requires a positive integer.");
                return 1;
            }
        }
        HashSet<string>? ops = null;
        if (args.Contains("--operators"))
        {
            var opsRaw = Opt(args, "--operators") ?? "";
            ops = opsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            var unknown = ops.Except(SpecMutator.AllOperators).ToList();
            if (ops.Count == 0 || unknown.Count > 0)
            {
                stderr.WriteLine($"Unknown mutation operator(s): {string.Join(", ", unknown)}. Available: {string.Join(", ", SpecMutator.AllOperators)}");
                return 1;
            }
        }
        HashSet<string>? verifies = args.Contains("--verify") ? [Opt(args, "--verify") ?? ""] : null;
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

        ProofCertificationResult? assurance = null;
        if (verifying && spec.Assurance is not null)
        {
            if (args.Any(a => a is "--operators" or "--verify" or "--max-mutants" or "--max-states"))
            {
                stderr.WriteLine("Assurance verification requires an unfiltered run. Use `aorg mutate` for scoped diagnostics.");
                return 1;
            }
            assurance = ProofCertifier.Certify(spec, Opt(args, "--backend") ?? "bfs", failOnVacuity: args.Contains("--fail-on-vacuity"));
            foreach (var failure in assurance.Failures) stderr.WriteLine(et.Fail(failure));
            if (!assurance.Passed && assurance.Mutations is null) return 1;
        }
        var report = assurance?.Mutations ?? MutationTester.Run(spec, options);

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                spec = spec.Name,
                baselinePassed = report.BaselinePassed,
                baselineFailure = report.BaselineFailure,
                complete = report.Complete,
                totalMutants = report.TotalMutants,
                unsupported = report.Unsupported,
                score = report.Score,
                killed = report.Killed,
                survived = report.Survived,
                inconclusive = report.Inconclusive,
                elapsedMs = report.ElapsedMs,
                mutants = report.Outcomes.Select(o => new
                {
                    id = o.Mutant.Id,
                    @operator = o.Mutant.Operator,
                    coverage = o.Mutant.Coverage,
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
            var targets = string.Join(", ", spec.Verifications.Where(v => verifies is null || verifies.Contains(v.Name)).Select(v => v.Name));
            stdout.WriteLine($"{t.Cyan("[MUTATE]")} {t.Bold(spec.Name)}: {report.Outcomes.Count}/{report.TotalMutants} mutants against verify {targets}");
            foreach (var gap in report.Unsupported)
            {
                var where = CounterexampleRenderer.Where(gap.Location);
                stdout.WriteLine($"  {t.Yellow("? unsupported")} {gap.Operator} {gap.Context}: `{gap.Original}` {where} {gap.Reason}");
            }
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
                        if (o.Hint is not null) stdout.WriteLine($"      {t.Dim($"hint [{o.Mutant.Coverage}]: {o.Hint}")}");
                        break;
                    default:
                        stdout.WriteLine($"  {t.Yellow($"? {o.Status,-9}")}{what} {t.Dim(o.Detail ?? "")}{loc}");
                        break;
                }
            }
            var score = report.Score is double percent ? $"{percent}%" : "N/A";
            var scoreText = $"{score} ({report.Killed} killed, {report.Survived} survived, {report.Inconclusive} inconclusive) in {report.ElapsedMs}ms";
            stdout.WriteLine($"{t.Cyan("[SCORE]")}  {(report.Complete && report.Survived == 0 ? t.Pass(scoreText) : t.Warn(scoreText))}");
        }

        if (!report.Complete)
        {
            stderr.WriteLine($"{et.Fail("FAIL:")} incomplete mutation run: {report.Outcomes.Count}/{report.TotalMutants} mutants checked, {report.Inconclusive} inconclusive, unsupported sites: {report.Unsupported.Count}. No score.");
            return 1;
        }
        if (report.Survived > 0 && !allowSurvivors)
        {
            if (!asJson)
                stderr.WriteLine($"{et.Fail("FAIL:")} {report.Survived} mutant(s) survived: the verify blocks cannot distinguish them from the original spec.");
            return 1;
        }
        return assurance is { Passed: false } ? 1 : 0;
    }

    private static string? Opt(string[] args, string flag)
    {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
