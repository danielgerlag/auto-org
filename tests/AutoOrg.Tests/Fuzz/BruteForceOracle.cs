using System.Text;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests.Fuzz;

/// <summary>`Unrepresentable`: the TLA+ backend refused the spec's own values (e.g. sub-milli Float literals).</summary>
public enum OracleOutcome { Passed, Skipped, Unrepresentable, Error, Inconclusive, FalsePass }

/// <summary>What the brute-force oracle concluded about a spec the derived-domain checker passed.</summary>
/// <param name="Level">The <see cref="BruteForceDomains.Level"/> TLC ran with (-1 when it didn't run).</param>
/// <param name="Minimized">For a false pass: the smallest spec found that still passes the reference and fails the oracle.</param>
public sealed record OracleResult(OracleOutcome Outcome, int Level, string Detail, EngineVerdict? Verdict = null, string? Minimized = null, string? Trace = null)
{
    /// <summary>False when TLC overflowed on the int32 edges and the oracle reran without them.</summary>
    public bool Int32Edges { get; init; } = true;

    public long ElapsedMs { get; init; }

    public override string ToString() => Outcome switch
    {
        OracleOutcome.Passed => $"PASS@L{Level}{(Int32Edges ? "" : "-noedges")}",
        OracleOutcome.FalsePass => $"FALSE-PASS@L{Level}{(Int32Edges ? "" : "-noedges")}:{Verdict}",
        _ => $"{Outcome.ToString().ToUpperInvariant()}"
    };
}

/// <summary>
/// Independent false-pass oracle: TLC on the spec with <see cref="BruteForceDomains"/> (wide per-type values that
/// don't come from <see cref="ValueDomains"/>). When the derived-domain checker passed a spec, any violation TLC finds
/// with these domains is a false pass; it is shrunk to a minimal spec (<see cref="Minimize"/>) and reported with TLC's
/// counterexample. The domains are capped so TLC finishes: the widest <see cref="BruteForceDomains.Level"/> whose
/// enumerated payload/judge sets have at most <see cref="MaxProduct"/> elements is used, falling back to the narrowest level
/// when TLC doesn't finish in time; specs that fit at no level, or time out at the narrowest one, are skipped.
/// </summary>
public static class BruteForceOracle
{
    public const int MaxProduct = 160;
    private const int MaxMinimizeAttempts = 250;

    /// <summary>TLC's time limit per oracle run (`AORG_FUZZ_ORACLE_TIMEOUT` seconds, default 60).</summary>
    public static int DefaultTimeoutSeconds =>
        int.TryParse(Environment.GetEnvironmentVariable("AORG_FUZZ_ORACLE_TIMEOUT"), out var t) && t > 0 ? t : 60;

    /// <summary>`AORG_FUZZ_BRUTEFORCE=1` runs the oracle on every seed; `0` turns it off for the fixed seeds too.</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("AORG_FUZZ_BRUTEFORCE") is "1" or "true";

    public static bool Disabled => Environment.GetEnvironmentVariable("AORG_FUZZ_BRUTEFORCE") is "0" or "false";

    /// <summary>Runs TLC with brute-force domains; <paramref name="referencePasses"/> decides what a false pass is when shrinking.</summary>
    public static OracleResult Check(string source, string workDir, Func<string, bool> referencePasses, bool minimize = true, int? timeoutSeconds = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int timeout = timeoutSeconds ?? DefaultTimeoutSeconds;
        var (result, verdict, run) = Run(source, workDir, timeout);
        if (result is not null) return result with { ElapsedMs = sw.ElapsedMilliseconds };
        var trace = Describe(run!);
        // A tight `ensures` no candidate satisfies fails closed; with other candidates than the reference's that is
        // the oracle's own incompleteness, not a reachable runtime violation.
        if (verdict!.Kind == "ContractViolation" && verdict.Property == "ENSURES_UNSATISFIED")
            return new(OracleOutcome.Inconclusive, run!.Level, $"no brute-force extern result satisfies `ensures`:\n{trace}", verdict, Trace: trace) { Int32Edges = run.Int32Edges, ElapsedMs = sw.ElapsedMilliseconds };
        string? minimized = null;
        if (minimize)
        {
            minimized = Minimize(source, src => referencePasses(src) && SameViolation(src, workDir, verdict, timeout));
            if (Run(minimized, workDir, timeout).Run is { } m) trace = Describe(m);
        }
        return new(OracleOutcome.FalsePass, run!.Level, $"the reference passed, but TLC with brute-force domains (level {run.Level}) found {verdict}", verdict, minimized, trace)
            { Int32Edges = run.Int32Edges, ElapsedMs = sw.ElapsedMilliseconds };
    }

    private sealed record TlcRun(TlcRunResult Result, int Level, bool Int32Edges);

    private static (OracleResult? Result, EngineVerdict? Verdict, TlcRun? Run) Run(string source, string workDir, int timeoutSeconds)
    {
        var spec = AorgParser.Parse(source);
        var verify = spec.Verifications[0];
        bool edges = true;
        var domains = BruteForceDomains.Fitting(spec, verify, MaxProduct);
        if (domains is null)
            return (new(OracleOutcome.Skipped, -1, $"domains too large (no level enumerates at most {MaxProduct} payloads/judge cells)"), null, null);
        while (true)
        {
            TlcRunResult r;
            var dir = Path.Combine(workDir, $"oracle-{Guid.NewGuid():N}");
            try { r = TlcRunner.VerifyOrgSpec(spec, verify, dir, timeoutSeconds, workers: 1, domains); }
            catch (TimeoutException)
            {
                // The state space grows with the domains: retry once with the narrowest level.
                if (domains.Level == BruteForceDomains.MaxLevel)
                    return (new(OracleOutcome.Skipped, domains.Level, $"TLC timed out after {timeoutSeconds}s (state space too large)") { Int32Edges = edges }, null, null);
                domains = new BruteForceDomains(spec, verify, BruteForceDomains.MaxLevel, edges);
                continue;
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { } }
            if (r.Passed) return (new(OracleOutcome.Passed, domains.Level, edges ? "" : "int32 edges left out after a TLC overflow") { Int32Edges = edges }, null, null);
            var verdict = EngineVerdict.FromTlc(r, verify.Temporals.FirstOrDefault()?.Name);
            if (verdict.Kind != "TlcError") return (null, verdict, new TlcRun(r, domains.Level, edges));
            // TLC's integers overflow on the int32 edges (the kernel reports EVAL_ERROR instead): retry without them.
            if (edges && domains.Int32Edges && domains.Level == 0 && verdict.Property is { } err
                && (err.Contains("overflow", StringComparison.OrdinalIgnoreCase) || err.Contains("number this big", StringComparison.Ordinal)))
            {
                edges = false;
                domains = new BruteForceDomains(spec, verify, domains.Level, int32Edges: false);
                continue;
            }
            var outcome = EngineDifferentialHarness.IsRepresentationRefusal(verdict.Property) ? OracleOutcome.Unrepresentable : OracleOutcome.Error;
            return (new(outcome, domains.Level, verdict.Property ?? "") { Int32Edges = edges }, null, null);
        }
    }

    private static bool SameViolation(string source, string workDir, EngineVerdict expected, int timeoutSeconds)
    {
        try
        {
            return Run(source, workDir, timeoutSeconds).Verdict is { } v && EngineDifferentialHarness.SameVerdict(v, expected, compareDepth: false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private static string Describe(TlcRun run)
    {
        if (run.Result.Counterexample is not { } cx)
            return string.Join("\n", run.Result.RawOutput.Split('\n').Where(l => l.StartsWith("State ", StringComparison.Ordinal) || l.StartsWith("/\\", StringComparison.Ordinal)).Take(60));
        var sb = new StringBuilder();
        for (int i = 0; i < cx.Steps.Count; i++)
            sb.Append($"  {i + 1}. {cx.Steps[i].Principal}: {Regex.Replace(cx.Steps[i].Action, @"(\w)\1{15,}", m => $"{m.Value[0]}<x{m.Length}>")}\n");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Greedy shrinking: drops whole blocks (`{ ... }` spanning lines), single lines and `bounds` entries, and lowers
    /// numeric bounds, keeping each change after which <paramref name="interesting"/> still holds, until nothing more
    /// can be removed (or the attempt budget runs out). Candidates that no longer parse or pass static analysis are skipped.
    /// </summary>
    public static string Minimize(string source, Func<string, bool> interesting)
    {
        int attempts = 0;
        bool Try(string candidate)
        {
            if (attempts >= MaxMinimizeAttempts) return false;
            try
            {
                var spec = AorgParser.Parse(candidate);
                if (spec.Verifications.Count == 0 || StaticAnalyzer.Analyze(spec).Any(d => d.Severity == "ERROR")) return false;
                attempts++;
                return interesting(candidate);
            }
            // A reduction the analyzer accepts can still be malformed for an engine (e.g. a `world_emit` of a dropped message).
            catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        }

        var current = source;
        int start = 0;
        bool changedThisPass = false;
        while (attempts < MaxMinimizeAttempts)
        {
            // Candidates are positional, so after a successful removal the next ones continue where it happened.
            var candidates = Candidates(current).ToList();
            int hit = -1;
            for (int k = start; k < candidates.Count && attempts < MaxMinimizeAttempts; k++)
            {
                if (candidates[k] == current || !Try(candidates[k])) continue;
                hit = k;
                break;
            }
            if (hit >= 0)
            {
                current = candidates[hit];
                start = hit;
                changedThisPass = true;
            }
            else if (changedThisPass && start > 0)
            {
                start = 0;
                changedThisPass = false;
            }
            else break;
        }
        return current;
    }

    /// <summary>One-step reductions of <paramref name="source"/>, largest first.</summary>
    private static IEnumerable<string> Candidates(string source)
    {
        var lines = source.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
        string Join(IEnumerable<string> ls) => string.Join("\n", ls) + "\n";
        var blocks = new List<(int Start, int End)>();
        for (int i = 1; i < lines.Count - 1; i++)
        {
            if (!lines[i].TrimEnd().EndsWith('{')) continue;
            int depth = 0;
            for (int j = i; j < lines.Count - 1; j++)
            {
                depth += lines[j].Count(c => c == '{') - lines[j].Count(c => c == '}');
                if (depth <= 0)
                {
                    if (j > i) blocks.Add((i, j));
                    break;
                }
            }
        }
        foreach (var (s, e) in blocks.OrderByDescending(b => b.End - b.Start))
            yield return Join(lines.Take(s).Concat(lines.Skip(e + 1)));
        for (int i = 1; i < lines.Count - 1; i++)
            yield return Join(lines.Take(i).Concat(lines.Skip(i + 1)));
        for (int i = 0; i < lines.Count; i++)
        {
            var m = Regex.Match(lines[i], @"^(\s*bounds \{ )(.*)( \})\s*$");
            if (!m.Success) continue;
            var entries = Regex.Matches(m.Groups[2].Value, @"\w+: \{[^}]*\}").Select(x => x.Value).ToList();
            for (int k = 0; k < entries.Count; k++)
            {
                yield return Replace(lines, i, m.Groups[1].Value + string.Join(" ", entries.Where((_, idx) => idx != k)) + m.Groups[3].Value);
                var num = Regex.Match(entries[k], @"^(Max\w+): \{(\d+)\}$");
                if (num.Success && int.Parse(num.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) > 1)
                {
                    var lowered = entries.ToList();
                    lowered[k] = $"{num.Groups[1].Value}: {{{int.Parse(num.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) - 1}}}";
                    yield return Replace(lines, i, m.Groups[1].Value + string.Join(" ", lowered) + m.Groups[3].Value);
                }
                var set = Regex.Match(entries[k], @"^(\w+): \{(.*)\}$");
                var items = set.Groups[2].Value.Split(", ");
                if (set.Success && items.Length > 1)
                    for (int x = 0; x < items.Length; x++)
                        yield return Replace(lines, i, m.Groups[1].Value + string.Join(" ", entries.Select((en, idx) => idx == k ? $"{set.Groups[1].Value}: {{{string.Join(", ", items.Where((_, ix) => ix != x))}}}" : en)) + m.Groups[3].Value);
            }
        }

        static string Replace(List<string> ls, int index, string line)
        {
            var copy = ls.ToList();
            copy[index] = line;
            return string.Join("\n", copy) + "\n";
        }
    }
}
