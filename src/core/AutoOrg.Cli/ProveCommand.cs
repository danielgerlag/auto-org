using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Cli;

/// <summary>`aorg prove` / `aorg verify --backend induction`: unbounded inductive proofs over an SMT solver.</summary>
internal static class ProveCommand
{
    public const string Usage =
        "aorg prove <spec.aorg> [--depth N] [--no-strengthen] [--learn-clauses] [--propose-cmd \"<command>\"] [--timeout-ms N] [--json]\n" +
        "  [--validate-samples N] [--validate-seed S]\n" +
        "  [--emit-smt <new-dir> | --check-smt <dir>] [--alethe] [--sat-witness]\n" +
        "  Export or replay direct proofs (no lemma search). --alethe requires flat UNSAT refutations checked\n" +
        "  by Carcara (cvc5 also required on PATH for export). --sat-witness independently checks SAT\n" +
        "  premises over Booleans and AStr equality. Both flags are optional and additional to replay.\n" +
        "  Unbounded proofs: per-actor invariants, conservation, ranked responses under fair_delivery, irreversible effect contracts\n" +
        "  and assume/guarantee messages via Z3, cvc5, Python z3-solver or AORG_SMT_SOLVER. Use BFS for approved_by.\n" +
        "  --learn-clauses enables Boolean predecessor blocking after template search (256 queries per actor).\n" +
        "  CTIs come with solver-checked strengthening lemmas; --propose-cmd pipes CTIs (JSON on stdin) to an external\n" +
        "  proposer (e.g. an LLM script) whose one-expression-per-line output is solver-checked, never trusted.\n" +
        "  [--apply [--write]]\n" +
        "  --apply shows the diff that declares solver-checked lemmas as explicit invariants and re-proves the patched spec\n" +
        "  without lemma search; --write also updates the file. Output ends with an assurance matrix per declared property.\n" +
        "  Proved obligations are translation-validated: real kernel turns of their handlers (N random per handler, default 24,\n" +
        "  plus solver-generated inputs) must be outcomes the SMT encoding admits. A mismatch marks the proof not fuzz-validated.\n" +
        "  --validate-samples 0 skips it.";

    public static bool HasArtifactOptions(string[] args) =>
        args.Any(a => a is "--emit-smt" or "--check-smt" or "--alethe" or "--sat-witness");

    public static InductionOptions ParseOptions(string[] args, Func<string[], string, string?> getOption, TextWriter stderr)
    {
        var depth = int.TryParse(getOption(args, "--depth"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 3;
        var timeout = int.TryParse(getOption(args, "--timeout-ms"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tm) && tm > 0 ? tm : 30_000;
        var proposeCmd = getOption(args, "--propose-cmd");
        var samples = int.TryParse(getOption(args, "--validate-samples"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var vs) && vs >= 0
            ? vs : InductionOptions.DefaultValidationSamples;
        long? seed = long.TryParse(getOption(args, "--validate-seed"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sd) ? sd : null;
        return new InductionOptions
        {
            ValidationSamples = samples,
            ValidationSeed = seed,
            BmcDepth = depth,
            TimeoutMs = timeout,
            Strengthen = !args.Contains("--no-strengthen"),
            MaxBlockingQueries = args.Contains("--learn-clauses") && !HasArtifactOptions(args) ? 256 : 0,
            CandidateProposer = proposeCmd is null ? null : req => RunProposer(proposeCmd, req, stderr)
        };
    }

    public static int Run(OrgSpec spec, string[] args, Func<string[], string, string?> getOption,
        TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et, bool json, Action<InductionReport>? onReport = null, bool matrix = true)
    {
        var options = ParseOptions(args, getOption, stderr);
        var apply = args.Contains("--apply");
        if (apply && (json || HasArtifactOptions(args) || !matrix))
            throw new ArgumentException("--apply works only with `aorg prove`, without --json, --emit-smt or --check-smt.");
        if (args.Contains("--write") && !apply)
            throw new ArgumentException("--write requires --apply.");
        var flags = args.Where(a => a is "--emit-smt" or "--check-smt").ToArray();
        var alethe = args.Contains("--alethe");
        var satWitness = args.Contains("--sat-witness");
        InductionReport report;
        if (!HasArtifactOptions(args))
            report = InductiveInvariantProver.Prove(spec, options);
        else
        {
            var dir = flags.Length == 1 ? getOption(args, flags[0]) : null;
            if (string.IsNullOrWhiteSpace(dir) || dir.StartsWith('-') || args.Contains("--propose-cmd"))
                throw new ArgumentException("Use exactly one of --emit-smt <new-dir> or --check-smt <dir>, without --propose-cmd.");
            var export = flags[0] == "--emit-smt";
            report = export
                ? SmtProofArtifacts.Export(spec, dir, options.TimeoutMs, alethe, options.BmcDepth, satWitness)
                : SmtProofArtifacts.Check(spec, dir, options.TimeoutMs, alethe, options.BmcDepth, satWitness);
            if (report.Passed)
                stderr.WriteLine($"[SMT] {(export ? "Exported" : "Checked")} {dir}: " +
                    ((alethe, satWitness) switch
                    {
                        (true, true) => "independently checked SAT witnesses and Carcara-checked Alethe UNSAT proofs.",
                        (false, true) => "independently checked SAT witnesses; UNSAT solver replay only.",
                        (true, false) => "SAT replay and Carcara-checked Alethe UNSAT proofs.",
                        _ => "solver replay only, not proof checking."
                    }));
            else if (report.Obligations.Any(o => o.Kind == "conservation" && !o.Holds))
                stderr.WriteLine("[SMT] No artifact accepted: conservation requires a direct proof for every handler.");
            else if (report.Obligations.Any(o => o.Kind == "effect" && o.Status == InductionStatus.Unsupported))
                stderr.WriteLine("[SMT] Unsupported effect obligation; no standalone package exported or verified. Use BFS for finite evidence.");
            else
                stderr.WriteLine("[SMT] Direct proof required. Add any strengthening lemmas as explicit invariants.");
        }
        onReport?.Invoke(report);
        var rows = AssuranceMatrix.FromInduction(spec, report);
        if (json)
        {
            var node = JsonNode.Parse(AssuranceReport.MatrixJson(report))!.AsObject();
            node["AssuranceMatrix"] = JsonNode.Parse(AssuranceReport.MatrixJson(rows));
            stdout.WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return report.Passed ? 0 : 1;
        }
        PrintReport(spec, report, options, stdout, stderr, t, et, matrix ? rows : null, animate: args[0]);
        if (apply) return ProofApply.Run(args[0], spec, report, options, args.Contains("--write"), stdout, stderr, t, et);
        return report.Passed ? 0 : 1;
    }

    public static void PrintReport(OrgSpec spec, InductionReport report, InductionOptions options, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et,
        IReadOnlyList<AssuranceRow>? matrix = null, string? animate = null)
    {
        bool conservation = spec.Verifications.Any(v => v.ConservationClaims.Count > 0);
        if (!report.SolverAvailable)
        {
            if (report.Obligations.Any(o => o.Kind == "binding"))
            {
                foreach (var error in report.Obligations)
                    stderr.WriteLine($"{et.Fail("[PROVE]")}  {error.Subject}: {error.Detail}");
                return;
            }
            stderr.WriteLine($"{et.Fail("[PROVE]")}  UNAVAILABLE — {report.Obligations.FirstOrDefault()?.Detail}");
            AssuranceReport.Unavailable(stderr, spec);
            stderr.WriteLine(et.Dim("  Nothing was proven unboundedly (this is not a pass)." +
                (conservation ? " Conservation has no bounded fallback." : " Bounded checks: `aorg verify`.")));
            if (matrix is not null) AssuranceReport.Matrix(stdout, matrix, t);
            return;
        }
        stdout.WriteLine($"{t.Cyan("[PROVE]")}  {t.Bold(report.OrgName)} — unbounded proofs {t.Dim($"(solver: {report.Solver})")}");
        AssuranceReport.InductionAssumptions(stdout);
        AssuranceReport.DeclaredAssumptions(stdout, spec);
        stdout.WriteLine($"  Solver timeout={options.TimeoutMs}ms; counterexample search depth={options.BmcDepth} (not a proof bound).");
        if (report.OutsideFragmentReasons.Count > 0)
            stdout.WriteLine($"  Outside the fuzz-validated fragment: {string.Join("; ", report.OutsideFragmentReasons)}." +
                (conservation ? " Conservation has no bounded fallback." : " Check finite scope with `aorg verify`."));
        foreach (var o in report.Obligations)
        {
            var tag = o.Kind switch
            {
                "invariant" => "[INDUCT]", "effect" => "[EFFECT]", "ranked_response" => "[RANK]  ",
                "guarantee" => "[GUAR]  ", "assumption" => "[ASSUME]", "conservation" => "[CONSERVE]", "key_invariant" => "[KEYREL]", _ => "[PROVE] "
            };
            var label = AssuranceReport.Label(o.Status);
            var status = o.Status switch
            {
                InductionStatus.Proved or InductionStatus.ProvedWithLemmas => t.Pass(label) + AssuranceReport.Fragment(o.FuzzValidated),
                InductionStatus.Unsupported or InductionStatus.Unknown => t.Warn(label),
                _ => t.Fail(label)
            };
            stdout.WriteLine($"{t.Cyan(tag)} {t.Bold(o.Subject)}: {status} {t.Dim(o.Detail)}");
            if (o.Covers is { Count: > 0 }) stdout.WriteLine($"  Declarations: {string.Join(", ", o.Covers)}");
            if (!o.Holds) stdout.WriteLine($"  {AssuranceReport.NextAction(o.Status, o.Kind)}");
            if (o.Validation is { } validation)
                stdout.WriteLine($"  Translation validation: {(validation.Mismatches > 0 ? t.Fail("MISMATCH") : validation.Agrees ? t.Pass("agrees") : t.Warn("incomplete"))} {t.Dim(validation.ToString())}");
            var extra = InductiveInvariantProver.FormatObligation(o);
            if (extra.Length > 0) stdout.Write(extra);
        }
        foreach (var b in report.BoundedOnly)
            stdout.WriteLine($"{t.Cyan("[BOUNDED]")} {t.Dim(b)}");
        if (report.BoundedOnly.Count > 0)
            stdout.WriteLine($"  Induction did not check these properties; use `aorg verify{(conservation ? " --backend induction" : "")}` for their finite results.");
        foreach (var n in report.Notes)
            stdout.WriteLine($"{t.Cyan("[NOTE]")}   {t.Dim(n)}");
        if (animate is not null && report.Obligations.Any(o => !o.Holds && (o.Cti is not null || o.Trace is { Count: > 0 })))
            stdout.WriteLine(t.Dim($"  Animate the counterexample: aorg viz {animate} --prove"));
        if (matrix is not null) AssuranceReport.Matrix(stdout, matrix, t);

        int proved = report.Obligations.Count(o => o.Holds);
        var summary = $"{proved}/{report.Obligations.Count} obligation(s) proven unboundedly; {report.Obligations.Count(o => o.FuzzValidated == true)} fuzz-validated; {report.BoundedOnly.Count} property(ies) bounded-only " +
                      $"({report.SolverQueries} solver queries, {report.ElapsedMs}ms).";
        if (report.Obligations.Count == 0)
            stdout.WriteLine($"{t.Warn("[NONE]")}   No unbounded obligations. Add a per-actor invariant or message contract.");
        else if (report.Passed) stdout.WriteLine($"{t.BoldGreen("[OK]")}     {summary}");
        else stderr.WriteLine($"{et.Fail("FAIL:")} {summary}");
    }

    /// <summary>
    /// Runs an external lemma proposer: CTI context as JSON on stdin, one candidate `.aorg` expression per stdout line
    /// (over `&lt;var&gt;.&lt;field&gt;`). Output is untrusted; the prover parses and solver-checks every line.
    /// </summary>
    private static IEnumerable<string> RunProposer(string command, StrengtheningRequest req, TextWriter stderr)
    {
        var payload = new JsonObject
        {
            ["actor"] = req.Actor,
            ["var"] = req.QuantVar,
            ["fields"] = new JsonArray(req.Fields.Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["type"] = f.TypeName }).ToArray()),
            ["invariants"] = new JsonArray(req.Invariants.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            ["instructions"] = $"Propose auxiliary invariants over `{req.QuantVar}.<field>` that rule out the counterexample pre-state. " +
                               "Print one .aorg boolean expression per line and nothing else."
        };
        if (req.Cti is { } cti)
        {
            payload["cti"] = new JsonObject
            {
                ["handler"] = cti.Handler,
                ["pre"] = Bindings(cti.PreState),
                ["message"] = Bindings(cti.Message),
                ["post"] = Bindings(cti.PostState)
            };
        }

        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", command } }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"could not start '{command}'");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.StandardInput.Write(payload.ToJsonString());
        proc.StandardInput.Close();
        if (!proc.WaitForExit(120_000))
        {
            try { proc.Kill(true); } catch { }
            throw new TimeoutException("lemma proposer timed out after 120s");
        }
        if (proc.ExitCode != 0)
            stderr.WriteLine($"lemma proposer exited with {proc.ExitCode}: {errTask.GetAwaiter().GetResult().Trim()}");
        return outTask.GetAwaiter().GetResult()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith('#'))
            .ToList();
    }

    private static JsonObject Bindings(IEnumerable<ModelBinding> bs)
    {
        var o = new JsonObject();
        foreach (var b in bs) o[b.Name] = b.Value;
        return o;
    }
}
