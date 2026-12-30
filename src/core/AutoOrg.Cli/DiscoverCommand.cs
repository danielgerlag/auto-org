using System.Text.Json;
using System.Text.Json.Serialization;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Cli;

internal static class DiscoverCommand
{
    public const string Usage =
        "aorg discover <spec.aorg> [--max-states N] [--json]\n" +
        "  Mine reachable states and check suggested invariants by SMT induction. Never edits or certifies the spec.\n" +
        "  --max-states caps BFS per verify block (default 10000). --json emits the advisory report.";

    public static int Run(OrgSpec spec, string[] args, TextWriter stdout, TextWriter stderr, bool json)
    {
        var maxStates = InvariantDiscovery.DefaultMaxStates;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--json") continue;
            if (args[i] == "--max-states" && i + 1 < args.Length && int.TryParse(args[++i], out maxStates) && maxStates > 0)
                continue;
            stderr.WriteLine("Expected --json or --max-states followed by a positive integer.\n" + Usage);
            return 1;
        }

        var report = InvariantDiscovery.Discover(spec, maxStates);
        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            }));
            return 0;
        }

        stdout.WriteLine($"[DISCOVER] {report.OrgName}: {report.Solver} ({report.SolverQueries} solver queries)");
        foreach (var s in report.Scenarios)
        {
            stdout.WriteLine($"  {s.Name}: {s.States} states, {(s.Complete ? "bounded exploration complete" : s.Failure)}");
            if (s.EffectTriggers is not null)
                foreach (var (effect, count) in s.EffectTriggers)
                    stdout.WriteLine($"    {effect}: {count} triggered committed calls (bounded)");
            foreach (var monitor in s.Monitors)
                AssuranceReport.Property(stdout, monitor, exhaustive: s.Complete);
        }
        foreach (var rank in report.Rankings)
        {
            var label = rank.Evidence == DiscoveryEvidence.Conditional
                ? "CONDITIONAL (unbounded)" : AssuranceReport.Label(rank.Induction);
            stdout.WriteLine($"[RANK] {rank.Subject}: {label} {rank.Detail}");
        }
        foreach (var note in report.Diagnostics) stdout.WriteLine($"[NOTE] {note}");
        foreach (var gap in report.EffectGaps)
            stdout.WriteLine($"[REVIEW {gap.Kind}] {gap.Operation}{(gap.Actor is null ? "" : $" from {gap.Actor}")}: {gap.Advice}");
        foreach (var item in report.Invariants)
        {
            stdout.WriteLine($"[{item.Evidence.ToString().ToUpperInvariant()}] {item.Witnesses} witnesses");
            stdout.WriteLine($"  {item.Declaration}");
            if (item.Evidence != DiscoveryEvidence.Proved && item.Induction != InductionStatus.Unavailable)
                stdout.WriteLine($"  {item.Induction}: {item.Detail}");
        }
        stdout.WriteLine("Advisory only. Review declarations together, add desired ones to a verify block and rerun `aorg verify` and `aorg prove`.");
        return 0;
    }
}
