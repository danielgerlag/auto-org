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
    internal sealed record LemmaEdit(SourceSpan Anchor, string Verify, string Name, string Lemma, string For);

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
                .MaxBy(s => (s!.EndLine, s.EndColumn));
            if (verify is null || anchor is null)
            {
                skipped.Add($"{o.Subject}: no verify block with a located invariant in {Path.GetFileName(rootFile)} to receive its lemmas.");
                continue;
            }
            if (edits.FirstOrDefault(e => e.Anchor.EndLine == anchor.EndLine && e.Anchor != anchor) is not null)
            {
                skipped.Add($"{o.Subject}: its verify block ends on line {anchor.EndLine} next to another block's invariant; put the blocks on separate lines.");
                continue;
            }
            var stem = covered?[1] ?? o.Subject.Replace('.', '_');
            int n = 1;
            foreach (var lemma in lemmas)
            {
                string name;
                do name = $"{stem}_Lemma{n++}"; while (!names.Add(name));
                edits.Add(new LemmaEdit(anchor, verify.Name, name, lemma, covered is null ? o.Subject : string.Join(".", covered)));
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

    // Solver lemmas have explicit quantifiers and must be siblings of a `for Actor` block, not inside it.
    private static IEnumerable<LemmaEdit> VerifyLevelEdits(string source, IReadOnlyList<LemmaEdit> edits)
    {
        var tokens = AorgParser.Tokenize(source);
        var scopes = new List<SourceSpan>();
        for (int i = 0; i + 2 < tokens.Count; i++)
        {
            if (tokens[i] is not { Kind: "IDENT", Text: "for" } || tokens[i + 2] is not { Kind: "SYM", Text: "{" })
                continue;
            var start = tokens[i];
            i += 2;
            int depth = 1;
            while (depth > 0 && ++i < tokens.Count)
            {
                if (tokens[i].Kind != "SYM") continue;
                if (tokens[i].Text == "{") depth++;
                if (tokens[i].Text == "}") depth--;
            }
            if (depth == 0)
                scopes.Add(new(start.Line, start.Col, tokens[i].EndLine, tokens[i].EndCol));
        }
        foreach (var edit in edits)
        {
            var pos = (edit.Anchor.Line, edit.Anchor.Column);
            var scope = scopes.FirstOrDefault(s => pos.CompareTo((s.Line, s.Column)) > 0 &&
                pos.CompareTo((s.EndLine, s.EndColumn)) < 0);
            yield return scope is null ? edit : edit with { Anchor = scope };
        }
    }

    internal static string Apply(string source, IReadOnlyList<LemmaEdit> edits)
    {
        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = Lines(source);
        foreach (var group in VerifyLevelEdits(source, edits).GroupBy(e => e.Anchor.EndLine).OrderByDescending(g => g.Key))
        {
            lines.RemoveAt(group.Key - 1);
            lines.InsertRange(group.Key - 1, Replacement(source, group.ToList()));
        }
        return string.Join(newline, lines);
    }

    private static List<string> Lines(string source) => source.Split('\n').Select(l => l.TrimEnd('\r')).ToList();

    /// <summary>
    /// The lines that replace the anchor invariant's last line: that line, then the lemmas. When the invariant shares its
    /// line with more of the block (`verify V { invariant P: ... }`), the rest moves below the lemmas so they stay
    /// inside the block.
    /// </summary>
    private static List<string> Replacement(string source, List<LemmaEdit> group)
    {
        var lines = Lines(source);
        var anchor = group[0].Anchor;
        var last = lines[anchor.EndLine - 1];
        int cut = Math.Min(Math.Max(anchor.EndColumn - 1, 0), last.Length);
        var rest = last[cut..].Trim();
        var first = lines[anchor.Line - 1];
        var lineIndent = new string(first.TakeWhile(char.IsWhiteSpace).ToArray());
        bool startsLine = first[..Math.Min(Math.Max(anchor.Column - 1, 0), first.Length)].Trim().Length == 0;
        var indent = startsLine ? lineIndent : lineIndent + "    ";
        var result = new List<string> { rest.Length == 0 ? last : last[..cut].TrimEnd() };
        foreach (var proof in group.GroupBy(e => e.For))
        {
            result.Add($"{indent}// Solver-checked lemmas for {proof.Key} (aorg prove --apply).");
            result.AddRange(proof.Select(e => $"{indent}invariant {e.Name}: {e.Lemma}"));
        }
        if (rest.Length > 0) result.Add(new string(last.TakeWhile(char.IsWhiteSpace).ToArray()) + rest);
        return result;
    }

    private static string Diff(string label, string source, IReadOnlyList<LemmaEdit> edits, CliTheme t)
    {
        var lines = Lines(source);
        var sb = new StringBuilder();
        sb.AppendLine(t.Dim($"--- a/{label}")).AppendLine(t.Dim($"+++ b/{label}"));
        int shift = 0;
        foreach (var group in VerifyLevelEdits(source, edits).GroupBy(e => e.Anchor.EndLine).OrderBy(g => g.Key))
        {
            var replaced = Replacement(source, group.ToList());
            bool kept = replaced[0] == lines[group.Key - 1];
            int from = Math.Max(1, group.Key - 1);
            int context = group.Key - from;
            sb.AppendLine(t.Cyan($"@@ -{from},{context + 1} +{from + shift},{context + replaced.Count} @@"));
            for (int i = from; i < group.Key; i++) sb.AppendLine(" " + lines[i - 1]);
            if (kept) sb.AppendLine(" " + lines[group.Key - 1]);
            else sb.AppendLine(t.Fail("-" + lines[group.Key - 1]));
            foreach (var added in kept ? replaced.Skip(1) : replaced) sb.AppendLine(t.Pass("+" + added));
            shift += replaced.Count - 1;
        }
        return sb.ToString();
    }
}
