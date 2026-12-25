using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Server;

/// <summary>One correctable finding about a spec. <see cref="Trace"/> is the shortest path to a broken rule.</summary>
public sealed record SpecProblem(string Code, string Message, string Fix, int? Line = null, IReadOnlyList<string>? Trace = null);

public sealed record SpecCheckResult(
    bool Ok, string Stage, IReadOnlyList<SpecProblem> Problems, IReadOnlyList<SpecProblem> Warnings,
    IReadOnlyList<string> CheckedRules, int StatesExplored)
{
    internal OrgSpec? Spec { get; init; }
}

/// <summary>Checks a spec the way an authoring agent needs it: every problem has a code, a place and a next step.</summary>
internal static partial class SpecCheck
{
    private const int MaxTraceSteps = 25;
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Fixes = new(LoadFixes);

    public static SpecCheckResult Run(string source)
    {
        OrgSpec spec;
        try { spec = AorgParser.Parse(source); }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or KeyNotFoundException or IOException)
        {
            return Fail("syntax", [new SpecProblem("SYNTAX", ex.Message,
                "Correct the source at that line. get_authoring_guide has the grammar and a complete example.", LineIn(ex.Message))]);
        }

        var diagnostics = StaticAnalyzer.Analyze(spec);
        var problems = new List<SpecProblem>();
        var warnings = new List<SpecProblem>();
        foreach (var d in diagnostics)
        {
            var problem = new SpecProblem(d.Code, d.Message, Fixes.Value.GetValueOrDefault(d.Code, "See the message."), d.Location?.Line ?? LineIn(d.Message));
            // An agent holding an irreversible tool has nobody between a model's output and a permanent action.
            if (d.Severity == "ERROR" || d.Code == AgentHoldsIrreversibleTool) problems.Add(problem);
            else warnings.Add(problem);
        }
        if (McpGateway.VerifiedInputs(spec).Count == 0)
            problems.Add(new SpecProblem("NO_CHECKED_INPUT", "No message from outside is covered by a checked rule, so nothing can be sent to this organization.",
                "Add a `verify` block with at least one invariant, and an `input Sender: Message -> Actor` line for each message people can send."));
        if (problems.Count > 0) return Fail("rules", problems, warnings) with { Spec = spec };

        var states = 0;
        foreach (var v in spec.Verifications)
        {
            VerificationReport report;
            try { report = OrgModelChecker.Verify(spec, v, maxStates: 50_000); }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or FormatException or ArgumentException)
            {
                problems.Add(new SpecProblem("CHECK_FAILED", $"{v.Name}: {ex.Message}", "Simplify this verify block or its bounds, then check again.", AorgSourceMap.Get(v)?.Line));
                continue;
            }
            states += report.ExploredStates;
            foreach (var w in report.Warnings ?? []) warnings.Add(new SpecProblem("CHECK_NOTE", $"{v.Name}: {w}", "Informational."));
            if (report.Passed) continue;
            var trace = report.CounterexampleTrace?.Take(MaxTraceSteps).Select((s, i) => $"{i + 1}. {s.Principal}: {s.Action}").ToList();
            problems.Add(new SpecProblem("RULE_BROKEN",
                $"{v.Name}: {report.ViolatedProperty ?? "a rule"} can be broken ({report.FailureKind ?? "violation"}).",
                trace is { Count: > 0 }
                    ? "Follow the trace: the last step breaks the rule. Add the missing `require`, approval or state update in the handler that runs there. Don't weaken the rule to make it pass."
                    : "Raise the bounds or simplify the organization so the check can finish.",
                AorgSourceMap.Get(v)?.Line, trace));
        }
        return new SpecCheckResult(problems.Count == 0, problems.Count == 0 ? "done" : "model_check", problems, warnings, ConsentSummary.Rules(spec), states) { Spec = spec };
    }

    public const string AgentHoldsIrreversibleTool = "AORG002";

    private static SpecCheckResult Fail(string stage, IReadOnlyList<SpecProblem> problems, IReadOnlyList<SpecProblem>? warnings = null)
        => new(false, stage, problems, warnings ?? [], [], 0);

    [GeneratedRegex(@"\b[Ll]ine (\d+)")]
    private static partial Regex LineNumber();

    private static int? LineIn(string message) => LineNumber().Match(message) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var line) ? line : null;

    [GeneratedRegex(@"^\| `(AORG\d{3})` \|.*(?<!\\)\| (?<fix>[^|]+?) \|\s*$", RegexOptions.Multiline)]
    private static partial Regex DiagnosticRow();

    /// <summary>The "How to fix" column of the published diagnostic index, so the two can't disagree.</summary>
    private static IReadOnlyDictionary<string, string> LoadFixes()
    {
        using var reader = new StreamReader(typeof(SpecCheck).Assembly.GetManifestResourceStream("Desktop.diagnostics.md")!);
        return DiagnosticRow().Matches(reader.ReadToEnd().ReplaceLineEndings("\n"))
            .GroupBy(m => m.Groups[1].Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Groups["fix"].Value, StringComparer.Ordinal);
    }
}
