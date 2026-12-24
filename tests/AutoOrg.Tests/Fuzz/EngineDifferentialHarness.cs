using System.Text;
using System.Text.RegularExpressions;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests.Fuzz;

/// <summary>An engine's verdict reduced to what all engines can report: pass, or the failure kind and property.</summary>
/// <param name="Depth">Steps in a safety counterexample (both engines report shortest ones), when known.</param>
public sealed record EngineVerdict(bool Passed, string? Kind, string? Property, int? Depth = null)
{
    public override string ToString() => Passed ? "PASS" : $"FAIL {Kind}:{Property}{(Depth is int d ? $"@{d}" : "")}";

    public static EngineVerdict FromBfs(VerificationReport r) =>
        r.Passed
            ? new(true, null, null)
            : new(false, r.FailureKind, r.FailureKind switch
                {
                    "MailboxLimitExceeded" => "MailboxLimitExceeded",
                    // "CODE: detail" — engines agree on the kernel outcome code, not on the wording of the detail.
                    "ContractViolation" => r.ViolatedProperty?.Split(':')[0],
                    _ => r.ViolatedProperty
                },
                r.FailureKind is "SafetyInvariant" or "MailboxLimitExceeded" ? r.CounterexampleTrace?.Count : null);

    /// <summary>
    /// TLC names <c>Inv_X</c>, <c>Inv_MailboxLimitExceeded</c>, <c>Inv_ContractViolation</c> (with the outcome code in
    /// the failure state), or reports a temporal violation without naming it.
    /// </summary>
    public static EngineVerdict FromTlc(TlcRunResult r, string? onlyTemporal)
    {
        if (r.Passed) return new(true, null, null);
        if (r.BackendError is { } err) return new(false, "TlcError", err);
        var text = r.ViolatedProperty ?? "";
        var inv = Regex.Match(text, @"Invariant (Inv_\w+) is violated");
        if (inv.Success)
        {
            var name = inv.Groups[1].Value["Inv_".Length..];
            if (name == "ContractViolation") return new(false, "ContractViolation", r.Counterexample?.AorgProperty);
            var states = Regex.Matches(r.RawOutput, @"^State (\d+):", RegexOptions.Multiline);
            int? depth = states.Count > 0 ? int.Parse(states[^1].Groups[1].Value) - 1 : null;
            return name == "MailboxLimitExceeded" ? new(false, "MailboxLimitExceeded", name, depth) : new(false, "SafetyInvariant", name, depth);
        }
        if (text.Contains("Temporal propert", StringComparison.Ordinal))
            return new(false, "TemporalLiveness", onlyTemporal);
        return new(false, "TlcError", text);
    }
}

public enum FuzzOutcome { Rejected, Skipped, Unrepresentable, Agree, Disagree }

public sealed record FuzzCaseResult(
    int Seed,
    FuzzOutcome Outcome,
    FuzzFeature Features,
    string Detail,
    EngineVerdict? Bfs = null,
    EngineVerdict? BfsUnreduced = null,
    EngineVerdict? Tlc = null,
    string? Replay = null,
    int BfsStates = 0,
    string? Walk = null,
    OracleResult? Oracle = null,
    EngineVerdict? TlcTyped = null)
{
    public override string ToString() =>
        $"seed {Seed,5} {Outcome,-9} bfs={Bfs?.ToString() ?? "-"} unreduced={BfsUnreduced?.ToString() ?? "-"} tlc={Tlc?.ToString() ?? "-"} typed={TlcTyped?.ToString() ?? "-"} replay={Replay ?? "-"} walk={Walk ?? "-"} oracle={Oracle?.ToString() ?? "-"} states={BfsStates} [{Features}] {Detail}";
}

/// <summary>
/// Runs one generated spec through the BFS checker (with and without reductions), TLC, and — for BFS safety
/// counterexamples — the runtime replay, and reports whether they agree. When BFS passes, random concrete executions
/// (<see cref="RandomRuntimeWalker"/>) must not break an invariant either: TLC shares the derived value domains, so
/// only independently drawn values can expose a domain that skipped a reachable violation; so can TLC with
/// brute-force domains (<see cref="BruteForceOracle"/>), when enabled.
/// </summary>
public static class EngineDifferentialHarness
{
    public const int MaxBfsStates = 20_000;
    private const int MaxUnreducedStates = 150_000;
    private const string NoReductions = "symmetry_reduction: false partial_order_reduction: false ";

    /// <summary>
    /// Replay verdicts other than Reproduced that the replayer's documented runtime-vs-checker differences explain
    /// (docs/verification.md, "Replaying counterexamples on the runtime"). Matched against its divergence lines.
    /// </summary>
    private static readonly (string Pattern, string Reason)[] AcceptedReplayDifferences =
    [
        ("escalates after emitting", "agent-escalates-after-emit"),
        // The kernel's live guard rolls back a turn that would break another actor invariant (the checkers report the
        // state instead), which stops the rest of that cascade before the target property is reached.
        ("INVARIANT_VIOLATION: Live local invariant", "live-invariant-guard-stops-cascade"),
    ];

    public static async Task<FuzzCaseResult> RunAsync(FuzzSpec fuzz, bool runTlc, bool runReplay, string workDir, bool runOracle = false, int? oracleTimeoutSeconds = null)
    {
        OrgSpec spec;
        try
        {
            spec = AorgParser.Parse(fuzz.Source);
            var errors = StaticAnalyzer.Analyze(spec).Where(d => d.Severity == "ERROR").ToList();
            // Keep exercising runtime/backend hit-policy violations on deliberately invalid unique tables.
            if (fuzz.ExpectedError is { } expected)
            {
                if (errors.FirstOrDefault(d => d.Code == expected) is not { } probe)
                    return new(fuzz.Seed, FuzzOutcome.Disagree, fuzz.Features, $"static: missing expected {expected}");
                errors.Remove(probe);
            }
            if (errors.Count > 0)
                return new(fuzz.Seed, FuzzOutcome.Rejected, fuzz.Features, $"static: {errors[0].Code} {errors[0].Message}");
        }
        catch (Exception ex)
        {
            return new(fuzz.Seed, FuzzOutcome.Rejected, fuzz.Features, $"parse: {ex.Message}");
        }

        var verify = spec.Verifications[0];
        var bfsReport = OrgModelChecker.Verify(spec, verify, MaxBfsStates);
        if (bfsReport.FailureKind == "StateLimitExceeded")
            return new(fuzz.Seed, FuzzOutcome.Skipped, fuzz.Features, "BFS state limit", BfsStates: bfsReport.ExploredStates);
        var bfs = EngineVerdict.FromBfs(bfsReport);
        var problems = new List<string>();
        var notes = new List<string>();

        var unreducedSource = fuzz.Source.Replace("    bounds { ", "    bounds { " + NoReductions, StringComparison.Ordinal);
        var unreducedSpec = AorgParser.Parse(unreducedSource);
        var unreducedReport = OrgModelChecker.Verify(unreducedSpec, unreducedSpec.Verifications[0], MaxUnreducedStates);
        EngineVerdict? unreduced = unreducedReport.FailureKind == "StateLimitExceeded" ? null : EngineVerdict.FromBfs(unreducedReport);
        // Partial-order reduction may lengthen counterexamples, so only the unreduced run is held to shortest depth.
        if (unreduced is not null && !SameVerdict(bfs, unreduced, compareDepth: false)
            && ExplainOrderDifference(fuzz.Source, bfs, unreduced, src => Bfs(src, unreducedLeg: false), src => Bfs(src, unreducedLeg: true), compareDepth: false) is null)
            problems.Add($"reductions change the verdict: {bfs} vs {unreduced}");

        EngineVerdict? tlc = null;
        EngineVerdict? tlcTyped = null;
        bool refused = false;
        bool ExpectedRefusal(string? detail)
        {
            // A fine scale is representable alone, but may put a utility weight or large float out of range.
            bool scaledOutOfRange = fuzz.Features.HasFlag(FuzzFeature.SubMilliGap)
                && (fuzz.Features & (FuzzFeature.Utility | FuzzFeature.FloatRange)) != 0
                && detail?.Contains("outside TLC's 32-bit integers", StringComparison.Ordinal) == true;
            if (!scaledOutOfRange && ((fuzz.Features & SpecFuzzer.TypeProbe.TlaUnrepresentable) == 0 || !IsRepresentationRefusal(detail)))
                return false;
            refused = true;
            return true;
        }
        try
        {
            var typedTla = SymbolicBackends.EmitTypedTlaModule(spec, verify);
            var untypedVars = SymbolicBackends.UntypedVariables(typedTla);
            if (untypedVars.Count > 0)
                problems.Add($"Snowcat-typed emitter left untyped variables: {string.Join(", ", untypedVars)}");
        }
        catch (TlaEmitException ex)
        {
            if (ExpectedRefusal(ex.Message)) notes.Add($"Snowcat-typed representation refusal: {ex.Message}");
            else problems.Add($"Snowcat-typed emitter failed: {ex.Message}");
        }

        // The TLA+ model still sums spend over every request, while BFS (like the runtime) checks each request's own
        // spend. Until the TLA+ backend tracks correlations, a TLC-only violation of a global spend invariant is that
        // known gap rather than a disagreement.
        var globalSpendInvariants = verify.Invariants.Where(i => i.TargetCollection == "__global__").Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        bool KnownSpendGap(EngineVerdict reference, EngineVerdict other)
        {
            if (other.Kind != "SafetyInvariant" || other.Property is null || !globalSpendInvariants.Contains(other.Property)
                || (reference.Kind == "SafetyInvariant" && reference.Property == other.Property))
                return false;
            refused = true;
            notes.Add($"TLA+ sums spend across requests (per-correlation parity follow-up): BFS {reference} vs TLC {other}");
            return true;
        }
        if (runTlc)
        {
            var reference = unreduced ?? bfs;
            bool depth = unreduced is not null;
            try
            {
                tlc = Tlc(fuzz.Source, workDir, snowcatTyped: false);
                if (tlc.Kind == "TlcError" && ExpectedRefusal(tlc.Property))
                    notes.Add($"TLA+ cannot represent this spec's values exactly (BFS {reference}): {tlc.Property}");
                else if (!SameVerdict(reference, tlc, depth) && !KnownSpendGap(reference, tlc)
                    && ExplainOrderDifference(fuzz.Source, reference, tlc, src => Bfs(src, unreducedLeg: depth), src => Tlc(src, workDir, snowcatTyped: false), depth) is null)
                {
                    problems.Add($"BFS{(depth ? " (unreduced)" : "")} vs TLC: {reference} vs {tlc}");
                }
            }
            catch (TimeoutException)
            {
                problems.Add("TLC timed out");
            }

            try
            {
                tlcTyped = Tlc(fuzz.Source, workDir, snowcatTyped: true);
                if (tlcTyped.Kind == "TlcError" && ExpectedRefusal(tlcTyped.Property))
                    notes.Add($"Typed TLA+ cannot represent this spec's values exactly (BFS {reference}): {tlcTyped.Property}");
                else if (!SameVerdict(reference, tlcTyped, depth) && !KnownSpendGap(reference, tlcTyped)
                    && ExplainOrderDifference(fuzz.Source, reference, tlcTyped, src => Bfs(src, unreducedLeg: depth), src => Tlc(src, workDir, snowcatTyped: true), depth) is null)
                {
                    problems.Add($"BFS{(depth ? " (unreduced)" : "")} vs TLC (Snowcat-typed): {reference} vs {tlcTyped}");
                }
            }
            catch (TimeoutException)
            {
                problems.Add("TLC (Snowcat-typed) timed out");
            }
        }

        string? walk = null;
        if (bfs.Passed)
        {
            var violation = RandomRuntimeWalker.FindViolation(spec, verify, fuzz.Seed);
            walk = violation is null ? "ok" : $"violates {violation.Property}";
            if (violation is not null)
                problems.Add($"BFS passed but a random runtime execution violates {violation}");
        }

        OracleResult? oracle = null;
        if (runOracle && bfs.Passed)
        {
            oracle = BruteForceOracle.Check(fuzz.Source, workDir, BfsPasses, timeoutSeconds: oracleTimeoutSeconds);
            if (oracle.Outcome == OracleOutcome.FalsePass)
                problems.Add($"BFS passed but TLC with brute-force domains found a violation: {oracle.Detail}\nminimized spec:\n{oracle.Minimized}\nTLC counterexample:\n{oracle.Trace}");
            else if (oracle.Outcome != OracleOutcome.Passed)
                notes.Add($"brute-force oracle {oracle.Outcome}: {oracle.Detail}");
        }

        string? replay = null;
        if (runReplay && fuzz.ExpectedError is { } code && bfsReport.FailureKind is "SafetyInvariant" or "ContractViolation")
        {
            // Invalid tables can still be model checked, but the runtime must refuse to load them.
            var scenario = CounterexampleScenario.FromReport(bfsReport, spec.Name, null, fuzz.Source);
            try
            {
                await CounterexampleReplayer.ReplayAsync(spec, scenario);
                problems.Add($"runtime accepted a table rejected by {code}");
            }
            catch (OrgBundleIntegrityException ex) when (ex.Message.Contains(code, StringComparison.Ordinal))
            {
                replay = $"Rejected({code})";
            }
        }
        else if (runReplay && bfsReport.FailureKind == "SafetyInvariant")
        {
            var scenario = CounterexampleScenario.FromReport(bfsReport, spec.Name, null, fuzz.Source);
            var result = await CounterexampleReplayer.ReplayAsync(spec, scenario);
            if (result.Reproduced) replay = "Reproduced";
            else
            {
                var accepted = AcceptedReplayDifferences.FirstOrDefault(d => result.Divergences.Any(x => x.Contains(d.Pattern, StringComparison.Ordinal)));
                if (accepted.Reason is not null)
                {
                    replay = $"{result.Verdict}({accepted.Reason})";
                    notes.Add($"accepted replay difference ({accepted.Reason}):\n{result.Describe()}");
                }
                else
                {
                    replay = result.Verdict.ToString();
                    problems.Add($"runtime replay {result.Verdict}:\n{result.Describe()}");
                }
            }
        }

        var outcome = problems.Count > 0 ? FuzzOutcome.Disagree : refused ? FuzzOutcome.Unrepresentable : FuzzOutcome.Agree;
        return new(fuzz.Seed, outcome, fuzz.Features,
            string.Join("\n", problems.Concat(notes)), bfs, unreduced, tlc, replay, bfsReport.ExploredStates, walk, oracle, tlcTyped);
    }

    /// <summary>TLC's refusal of values it can't hold exactly (sub-milli Floats, integers beyond its 32-bit range).</summary>
    public static bool IsRepresentationRefusal(string? error) =>
        error is not null && (error.Contains("exactly", StringComparison.Ordinal) || error.Contains("32-bit", StringComparison.Ordinal)
            || error.Contains("overflow", StringComparison.OrdinalIgnoreCase));

    public static bool SameVerdict(EngineVerdict a, EngineVerdict b, bool compareDepth) =>
        a.Passed == b.Passed
        && (a.Passed || (a.Kind == b.Kind && (a.Kind == "TemporalLiveness" || a.Property == b.Property)))
        && (!compareDepth || a.Depth is null || b.Depth is null || a.Depth == b.Depth);

    /// <summary>
    /// Two failing engines may report different violated properties when several are reachable: each stops at the first
    /// one its search order meets. They agree if each engine also fails the other's property when checked alone. When
    /// depths are compared, both counterexamples must be equally short, and a MailboxLimitExceeded at that same depth
    /// (always checked, so it can't be isolated away) counts as a tie.
    /// </summary>
    private static string? ExplainOrderDifference(string source, EngineVerdict a, EngineVerdict b,
        Func<string, EngineVerdict> engineA, Func<string, EngineVerdict> engineB, bool compareDepth)
    {
        if (a.Passed || b.Passed) return null;
        if (compareDepth && a.Depth is int da && b.Depth is int db && da != db) return null;
        bool Confirms(EngineVerdict got, EngineVerdict expected) =>
            SameVerdict(got, expected, compareDepth)
            || (compareDepth && got.Kind == "MailboxLimitExceeded" && got.Depth is not null && got.Depth == expected.Depth);
        return Confirms(engineA(OnlyProperty(source, b)), b) && Confirms(engineB(OnlyProperty(source, a)), a) ? "different first violation" : null;
    }

    /// <summary>The source with only the failed property kept (MailboxLimitExceeded is always checked, so it keeps none).</summary>
    public static string OnlyProperty(string source, EngineVerdict failed)
    {
        var sb = new StringBuilder();
        foreach (var line in source.Split('\n'))
        {
            var t = line.TrimStart();
            bool property = t.StartsWith("invariant ", StringComparison.Ordinal) || t.StartsWith("temporal ", StringComparison.Ordinal);
            if (property)
            {
                var name = t.Split(' ', 3)[1].TrimEnd(':');
                bool keep = failed.Kind switch
                {
                    "SafetyInvariant" => name == failed.Property,
                    "TemporalLiveness" => t.StartsWith("temporal ", StringComparison.Ordinal),
                    _ => false
                };
                if (!keep) continue;
            }
            sb.Append(line).Append('\n');
        }
        return sb.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>Whether the BFS checker passes the spec within its state limit.</summary>
    public static bool BfsPasses(string source)
    {
        var spec = AorgParser.Parse(source);
        var r = OrgModelChecker.Verify(spec, spec.Verifications[0], MaxBfsStates);
        return r.Passed;
    }

    private static EngineVerdict Bfs(string source, bool unreducedLeg)
    {
        if (unreducedLeg) source = source.Replace("    bounds { ", "    bounds { " + NoReductions, StringComparison.Ordinal);
        var spec = AorgParser.Parse(source);
        return EngineVerdict.FromBfs(OrgModelChecker.Verify(spec, spec.Verifications[0], unreducedLeg ? MaxUnreducedStates : MaxBfsStates));
    }

    private static EngineVerdict Tlc(string source, string workDir, bool snowcatTyped = false)
    {
        var spec = AorgParser.Parse(source);
        var verify = spec.Verifications[0];
        var dir = Path.Combine(workDir, $"tlc-{(snowcatTyped ? "typed-" : "")}{Guid.NewGuid():N}");
        try
        {
            var r = TlcRunner.VerifyOrgSpec(spec, verify, dir, timeoutSeconds: 90, workers: 1, snowcatTyped: snowcatTyped);
            return EngineVerdict.FromTlc(r, verify.Temporals.FirstOrDefault()?.Name);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
