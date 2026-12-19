using System.Text;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Cli;

/// <summary>
/// `aorg prove --apply`: declares the solver-checked lemmas a proof relied on as explicit invariants of the verify block
/// that owns the proved property, then re-proves the patched spec without lemma search. Edits insert whole lines after
/// the block's last invariant, so existing formatting and comments are untouched; lemmas already declared are skipped.
/// </summary>
internal static class ProofApply
{
    internal sealed record LemmaEdit(int AfterLine, string Verify, string Name, string Lemma, string For);

    internal sealed record Plan(IReadOnlyList<LemmaEdit> Edits, IReadOnlyList<string> Skipped);

    public static int Run(string specPath, OrgSpec spec, InductionReport report, InductionOptions options, bool write,
        TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et)
    {
        var path = Path.GetFullPath(specPath);
        var source = File.ReadAllText(path);
        var plan = PlanEdits(spec, report, path);
        foreach (var skipped in plan.Skipped) stdout.WriteLine($"{t.Cyan("[APPLY]")}  {t.Warn("skipped")} {skipped}");
        if (plan.Edits.Count == 0)
        {
            stdout.WriteLine($"{t.Cyan("[APPLY]")}  Nothing to apply: no proof relies on undeclared lemmas.");
            return report.Passed ? 0 : 1;
        }

        var patched = Apply(source, plan.Edits);
        stdout.WriteLine($"{t.Cyan("[APPLY]")}  {plan.Edits.Count} solver-checked lemma(s) for " +
            $"{plan.Edits.Select(e => e.For).Distinct().Count()} proof(s) -> {specPath}");
        stdout.Write(Diff(specPath, source, plan.Edits, t));

        var patchedSpec = AorgParser.Parse(patched, Path.GetDirectoryName(path));
        if (StaticAnalyzer.Analyze(patchedSpec).FirstOrDefault(d => d.Severity == "ERROR") is { } error)
        {
            stderr.WriteLine($"{et.Fail("[APPLY]")}  Patched spec fails static analysis ({error.Code}: {error.Message}); file not changed.");
            return 1;
        }
        var confirm = InductiveInvariantProver.Prove(patchedSpec, new InductionOptions
        {
            BmcDepth = options.BmcDepth, TimeoutMs = options.TimeoutMs, Solver = options.Solver, Strengthen = false
        });
        var regressed = report.Obligations.Where(o => o.Holds)
            .Where(o => confirm.Obligations.FirstOrDefault(c => c.Subject == o.Subject) is not { Status: InductionStatus.Proved })
            .Select(o => o.Subject)
            .Concat(confirm.Obligations.Where(c => plan.Edits.Any(e => c.Covers?.Contains($"{e.Verify}.{e.Name}") == true) && !c.Holds).Select(c => c.Subject))
            .Distinct().ToList();
        if (!confirm.SolverAvailable || regressed.Count > 0)
        {
            stderr.WriteLine($"{et.Fail("[APPLY]")}  Re-proof without lemma search failed for {(regressed.Count > 0 ? string.Join(", ", regressed) : "the patched spec")}; file not changed.");
            return 1;
        }
        int direct = confirm.Obligations.Count(o => o.Status == InductionStatus.Proved);
        stdout.WriteLine($"{t.Cyan("[APPLY]")}  Re-proved without lemma search: {direct}/{confirm.Obligations.Count} obligation(s) prove directly.");
        if (!write)
        {
            stdout.WriteLine($"{t.Cyan("[APPLY]")}  Dry run. Add --write to update {specPath}.");
            return confirm.Passed ? 0 : 1;
        }
        File.WriteAllText(path, patched);
        stdout.WriteLine($"{t.BoldGreen("[APPLY]")}  Updated {specPath}.");
        return confirm.Passed ? 0 : 1;
    }

    internal static Plan PlanEdits(OrgSpec spec, InductionReport report, string rootFile)
    {
        var edits = new List<LemmaEdit>();
        var skipped = new List<string>();
        var declared = spec.Verifications.SelectMany(v => v.Invariants)
            .Select(i => $"forall {i.QuantifierVar} in {i.TargetCollection}: {AorgExprPrinter.Print(i.Predicate)}")
            .ToHashSet(StringComparer.Ordinal);
        var names = spec.Verifications.SelectMany(v => v.Invariants.Select(i => i.Name).Concat(v.Temporals.Select(x => x.Name))
                .Concat(v.EffectList.Select(e => e.Name)).Concat((v.Responses ?? []).Select(r => r.Name))
                .Concat((v.Precedences ?? []).Select(p => p.Name)).Concat(v.ConservationClaims.Select(c => c.Name)))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var o in report.Obligations.Where(o => o.Holds && o.SuggestedLemmas is { Count: > 0 }))
        {
            var lemmas = o.SuggestedLemmas!.Where(declared.Add).ToList();
            if (lemmas.Count == 0) continue;
            var covered = o.Covers is [var first, ..] ? first.Split('.', 2) : null;
            var verify = covered is null ? BlockFor(spec, lemmas[0]) : spec.Verifications.FirstOrDefault(v => v.Name == covered[0]);
            var anchor = verify?.Invariants.Select(AorgSourceMap.Get)
                .Where(s => s is not null && (s.File is null || string.Equals(Path.GetFullPath(s.File), rootFile, StringComparison.Ordinal)))
                .MaxBy(s => s!.EndLine);
            if (verify is null || anchor is null)
            {
                skipped.Add($"{o.Subject}: no verify block with a located invariant in {Path.GetFileName(rootFile)} to receive its lemmas.");
                continue;
            }
            var stem = covered?[1] ?? o.Subject.Replace('.', '_');
            int n = 1;
            foreach (var lemma in lemmas)
            {
                string name;
                do name = $"{stem}_Lemma{n++}"; while (!names.Add(name));
                edits.Add(new LemmaEdit(anchor.EndLine, verify.Name, name, lemma, covered is null ? o.Subject : string.Join(".", covered)));
            }
        }
        return new Plan(edits, skipped);
    }

    // A guarantee's lemmas are actor invariants: put them where that actor's invariants live.
    private static VerifyDecl? BlockFor(OrgSpec spec, string lemma)
    {
        var actor = lemma.Split(' ', 4) is ["forall", _, "in", var rest] ? rest.Split(':')[0] : null;
        return spec.Verifications.FirstOrDefault(v => v.Invariants.Any(i => i.TargetCollection == actor))
            ?? spec.Verifications.FirstOrDefault(v => v.Invariants.Count > 0);
    }

    internal static string Apply(string source, IReadOnlyList<LemmaEdit> edits)
    {
        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = source.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        foreach (var group in edits.GroupBy(e => e.AfterLine).OrderByDescending(g => g.Key))
            lines.InsertRange(group.Key, Inserted(lines, group.ToList()));
        return string.Join(newline, lines);
    }

    private static IEnumerable<string> Inserted(List<string> lines, List<LemmaEdit> group)
    {
        var anchor = lines[group[0].AfterLine - 1];
        // The anchor invariant may span lines; indent like the line that starts it.
        int start = group[0].AfterLine - 1;
        while (start > 0 && !lines[start].TrimStart().StartsWith("invariant ", StringComparison.Ordinal)) start--;
        var indent = new string(lines[start].TakeWhile(char.IsWhiteSpace).ToArray());
        if (indent.Length == 0) indent = new string(anchor.TakeWhile(char.IsWhiteSpace).ToArray());
        foreach (var proof in group.GroupBy(e => e.For))
        {
            yield return $"{indent}// Solver-checked lemmas for {proof.Key} (aorg prove --apply).";
            foreach (var e in proof) yield return $"{indent}invariant {e.Name}: always {e.Lemma}";
        }
    }

    private static string Diff(string label, string source, IReadOnlyList<LemmaEdit> edits, CliTheme t)
    {
        var lines = source.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var sb = new StringBuilder();
        sb.AppendLine(t.Dim($"--- a/{label}")).AppendLine(t.Dim($"+++ b/{label}"));
        int shift = 0;
        foreach (var group in edits.GroupBy(e => e.AfterLine).OrderBy(g => g.Key))
        {
            var added = Inserted(lines, group.ToList()).ToList();
            int from = Math.Max(1, group.Key - 1);
            sb.AppendLine(t.Cyan($"@@ -{from},{group.Key - from + 1} +{from + shift},{group.Key - from + 1 + added.Count} @@"));
            for (int i = from; i <= group.Key; i++) sb.AppendLine(" " + lines[i - 1]);
            foreach (var a in added) sb.AppendLine(t.Pass("+" + a));
            shift += added.Count;
        }
        return sb.ToString();
    }
}
