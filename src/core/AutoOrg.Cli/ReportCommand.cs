using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using AutoOrg.Visualizer;

namespace AutoOrg.Cli;

/// <summary>
/// `aorg report`: scans one or more paths/globs for `.aorg` specs, runs verification/certification (and optional
/// mutation testing), and emits a normalized JSON report, SARIF 2.1.0, GitHub-flavored Markdown summary, rolling
/// history, and a self-contained static verification dashboard.
/// </summary>
public static class ReportCommand
{
    public const string ReportSchema = "https://auto-org.dev/verification-report/v1";

    public const string Usage =
        "aorg report [path|glob]... [--out <dir>] [--json [file]] [--sarif <file>] [--markdown <file>] [--history <file>]\n" +
        "            [--backend bfs|tlc|apalache|z3|induction] [--mutate] [--fail-on-vacuity] [--strict] [--allow-failures]\n" +
        "            [--exclude <glob>]... [--expected-fail <glob>]... [--repo <owner/repo>] [--commit <sha>] [--branch <name>] [--run-url <url>]\n" +
        "  Verify all matching .aorg specs and generate a CI report (JSON, SARIF 2.1.0, Markdown summary, and static HTML dashboard).";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", "bin", "obj", "node_modules", ".aorg", ".venv", "venv", "__pycache__", ".vs", ".idea"
    };

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CliTheme t, CliTheme et)
    {
        var inputs = new List<string>();
        var excludes = new List<string>();
        var expectedFails = new List<string>();
        string? outDir = null;
        string? jsonPath = null;
        bool jsonStdout = false;
        string? sarifPath = null;
        string? markdownPath = null;
        string? historyPath = null;
        string backend = "bfs";
        bool runMutate = false;
        bool failOnVacuity = false;
        bool strict = false;
        bool allowFailures = false;
        string? repoName = null;
        string? commitSha = null;
        string? branchName = null;
        string? runUrl = null;
        string? rootDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-o":
                case "--out":
                    if (!TryTakeValue(args, ref i, arg, stderr, out outDir)) return 1;
                    break;
                case "--json":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-') && args[i + 1].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        jsonPath = args[++i];
                    else
                        jsonStdout = true;
                    break;
                case "--json-out":
                    if (!TryTakeValue(args, ref i, arg, stderr, out jsonPath)) return 1;
                    break;
                case "--sarif":
                    if (!TryTakeValue(args, ref i, arg, stderr, out sarifPath)) return 1;
                    break;
                case "--markdown":
                case "--summary":
                    if (!TryTakeValue(args, ref i, arg, stderr, out markdownPath)) return 1;
                    break;
                case "--history":
                    if (!TryTakeValue(args, ref i, arg, stderr, out historyPath)) return 1;
                    break;
                case "--backend":
                    if (!TryTakeValue(args, ref i, arg, stderr, out var b)) return 1;
                    backend = b!.ToLowerInvariant();
                    break;
                case "--mutate":
                    runMutate = true;
                    break;
                case "--fail-on-vacuity":
                    failOnVacuity = true;
                    break;
                case "--strict":
                    strict = true;
                    break;
                case "--allow-failures":
                    allowFailures = true;
                    break;
                case "--exclude":
                    if (!TryTakeValue(args, ref i, arg, stderr, out var ex)) return 1;
                    excludes.Add(ex!);
                    break;
                case "--expected-fail":
                    if (!TryTakeValue(args, ref i, arg, stderr, out var ef)) return 1;
                    expectedFails.Add(ef!);
                    break;
                case "--repo":
                    if (!TryTakeValue(args, ref i, arg, stderr, out repoName)) return 1;
                    break;
                case "--commit":
                    if (!TryTakeValue(args, ref i, arg, stderr, out commitSha)) return 1;
                    break;
                case "--branch":
                    if (!TryTakeValue(args, ref i, arg, stderr, out branchName)) return 1;
                    break;
                case "--run-url":
                    if (!TryTakeValue(args, ref i, arg, stderr, out runUrl)) return 1;
                    break;
                case "--root":
                    if (!TryTakeValue(args, ref i, arg, stderr, out rootDir)) return 1;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        stderr.WriteLine($"{et.Fail("FAIL:")} Unknown option '{arg}'.\n{Usage}");
                        return 1;
                    }
                    inputs.Add(arg);
                    break;
            }
        }

        if (!ProofCertifier.Backends.Contains(backend))
        {
            stderr.WriteLine($"{et.Fail("FAIL:")} Unsupported --backend '{backend}'. Expected {string.Join(", ", ProofCertifier.Backends)}.");
            return 1;
        }

        var baseDir = Path.GetFullPath(rootDir ?? Directory.GetCurrentDirectory());
        if (inputs.Count == 0) inputs.Add(".");

        var specFiles = DiscoverSpecs(baseDir, inputs, excludes);
        if (specFiles.Count == 0)
        {
            stderr.WriteLine($"{et.Fail("FAIL:")} No .aorg files matched the given path(s).");
            return 1;
        }

        var repoMeta = ResolveRepositoryMetadata(baseDir, repoName, commitSha, branchName, runUrl);
        var totalSw = Stopwatch.StartNew();
        var entries = new List<ReportSpecEntry>(specFiles.Count);

        foreach (var fullPath in specFiles)
        {
            var relPath = NormalizePath(Path.GetRelativePath(baseDir, fullPath));
            bool isExpectedFail = expectedFails.Any(pattern => MatchesGlob(relPath, pattern));
            var entry = VerifyOne(fullPath, relPath, baseDir, backend, runMutate, failOnVacuity, strict, isExpectedFail);
            entries.Add(entry);

            if (!jsonStdout)
            {
                var badge = entry.Status switch
                {
                    "strict_formal" => t.BoldGreen("STRICT "),
                    "dev_bfs" => t.Cyan("DEV_BFS"),
                    "expected_fail" => t.Warn("EXPFAIL"),
                    "library" => t.Dim("LIBRARY"),
                    _ => t.Fail("FAIL   ")
                };
                var label = string.IsNullOrEmpty(entry.OrgName) ? relPath : $"{entry.OrgName} ({relPath})";
                var stats = entry.Coverage is { } cov
                    ? t.Dim($" [{cov.PropertiesProved}/{cov.PropertiesChecked} props, {cov.ExploredStates} states, {entry.ElapsedMs}ms]")
                    : t.Dim($" [{entry.ElapsedMs}ms]");
                stdout.WriteLine($"  [{badge}] {label}{stats}");
            }
        }

        totalSw.Stop();

        var summary = BuildSummary(entries, totalSw.ElapsedMilliseconds);
        var document = new VerificationReportDocument(
            ReportSchema,
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            new ReportVerifierInfo(ProofCertifier.VerifierBuild.Tool, ProofCertifier.VerifierBuild.Version, backend, runMutate, strict),
            repoMeta,
            summary,
            entries);

        var history = UpdateHistory(historyPath, document);

        if (jsonStdout)
            stdout.WriteLine(JsonSerializer.Serialize(document, JsonOptions));

        if (!string.IsNullOrWhiteSpace(jsonPath))
        {
            EnsureParentDir(jsonPath);
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(document, JsonOptions), Utf8NoBom);
        }

        if (!string.IsNullOrWhiteSpace(sarifPath))
        {
            EnsureParentDir(sarifPath);
            File.WriteAllText(sarifPath, BuildSarif(document), Utf8NoBom);
        }

        if (!string.IsNullOrWhiteSpace(markdownPath))
        {
            EnsureParentDir(markdownPath);
            File.WriteAllText(markdownPath, BuildMarkdownSummary(document), Utf8NoBom);
        }

        if (!string.IsNullOrWhiteSpace(outDir))
        {
            WriteDashboard(outDir, document, history);
            if (!jsonStdout)
                stdout.WriteLine($"{t.Cyan("[DASH]")}   Wrote verification dashboard to {Path.GetFullPath(outDir)}");
        }

        if (!jsonStdout)
        {
            var summaryLine = $"{summary.TotalSpecs} spec(s): {summary.StrictFormal} strict_formal, {summary.DevBfs} dev_bfs, " +
                              $"{summary.ExpectedFail} expected_fail, {summary.Failed} failed ({summary.ElapsedMs}ms)";
            stdout.WriteLine(summary.Failed == 0
                ? $"{t.BoldGreen("[OK]")}     {summaryLine}"
                : $"{t.Fail("[FAIL]")}   {summaryLine}");
        }

        return summary.Failed == 0 || allowFailures ? 0 : 1;
    }

    private static ReportSpecEntry VerifyOne(
        string fullPath,
        string relPath,
        string baseDir,
        string backend,
        bool runMutate,
        bool failOnVacuity,
        bool strict,
        bool expectedFail)
    {
        var sw = Stopwatch.StartNew();
        string source;
        try
        {
            source = File.ReadAllText(fullPath);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ReportSpecEntry
            {
                Path = relPath,
                Status = expectedFail ? "expected_fail" : "failed",
                Tier = "failed",
                Stage = "read",
                ExpectedFail = expectedFail,
                ElapsedMs = sw.ElapsedMilliseconds,
                Failures = [ex.Message]
            };
        }

        if (AorgParser.IsLibrarySource(source))
        {
            sw.Stop();
            return new ReportSpecEntry
            {
                Path = relPath,
                Status = "library",
                Tier = "library",
                Stage = "parse",
                ExpectedFail = false,
                ElapsedMs = sw.ElapsedMilliseconds,
                Notes = ["Library module (no root org declaration)."]
            };
        }

        OrgSpec spec;
        try
        {
            spec = AorgParser.ParseFile(fullPath);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var (line, col) = TryExtractLineCol(ex.Message);
            return new ReportSpecEntry
            {
                Path = relPath,
                Status = expectedFail ? "expected_fail" : "failed",
                Tier = "failed",
                Stage = "parse",
                ExpectedFail = expectedFail,
                ElapsedMs = sw.ElapsedMilliseconds,
                Failures = [ex.Message],
                Diagnostics = [new ReportDiagnostic("ERROR", "AORG_PARSE", ex.Message, relPath, line, col)]
            };
        }

        string contractHash, lawHash;
        List<ReportDiagnostic> staticDiags;
        try
        {
            (contractHash, lawHash) = OrgBundle.ComputeHashes(spec);
            staticDiags = StaticAnalyzer.Analyze(spec)
                .Select(d => new ReportDiagnostic(
                    d.Severity,
                    d.Code,
                    d.Message,
                    FormatSpanFile(d.Location?.File, baseDir, relPath),
                    d.Location?.Line,
                    d.Location?.Column))
                .ToList();
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ReportSpecEntry
            {
                Path = relPath,
                OrgName = spec.Name,
                OrgVersion = spec.Version,
                AssuranceName = spec.Assurance?.Name,
                Status = expectedFail ? "expected_fail" : "failed",
                Tier = "failed",
                Stage = "static",
                ExpectedFail = expectedFail,
                ElapsedMs = sw.ElapsedMilliseconds,
                Failures = [ex.Message],
                Diagnostics = [new ReportDiagnostic("ERROR", "AORG_STATIC", ex.Message, relPath, null, null)]
            };
        }

        object? topology = null;
        try
        {
            var emptyConfig = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>());
            topology = OrgTopologyBuilder.BuildTopology(spec, emptyConfig, null);
        }
        catch
        {
            // Topology is best-effort for visualization; verification results remain authoritative.
        }

        var modelReports = new List<(VerifyDecl Verify, VerificationReport Report)>();
        string effectiveBackend = backend;
        if (effectiveBackend == "bfs" && spec.Verifications.Any(v => v.ConservationClaims.Count > 0 || v.KeyRelationClaims.Count > 0))
            effectiveBackend = "induction";

        ProofCertificationResult certResult;
        try
        {
            certResult = ProofCertifier.Certify(
                spec,
                effectiveBackend,
                failOnVacuity: failOnVacuity,
                onModel: (v, rep) => modelReports.Add((v, rep)));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ReportSpecEntry
            {
                Path = relPath,
                OrgName = spec.Name,
                OrgVersion = spec.Version,
                AssuranceName = spec.Assurance?.Name,
                ContractSha256 = contractHash,
                LawSha256 = lawHash,
                Status = expectedFail ? "expected_fail" : "failed",
                Tier = "failed",
                Stage = "verify",
                ExpectedFail = expectedFail,
                ElapsedMs = sw.ElapsedMilliseconds,
                Failures = [ex.Message],
                Diagnostics = staticDiags,
                Topology = topology
            };
        }

        var cert = certResult.Certificate ?? certResult.RejectedEvidence;
        var blockers = cert is not null ? cert.StrictFormalBlockers().ToList() : new List<string>();
        var failures = certResult.Failures.ToList();

        ReportCounterexample? counterexample = null;
        if (certResult.FailedModel is { } failed && failed.Report.CounterexampleTrace is { } trace)
        {
            var why = OrgModelChecker.ExplainViolation(spec, failed.Verify, failed.Report);
            var initState = OrgModelChecker.InitialTraceState(spec, failed.Verify);
            counterexample = new ReportCounterexample(
                failed.Verify.Name,
                failed.Report.FailureKind,
                failed.Report.ViolatedProperty,
                failed.Report.LoopStartIndex,
                why is null ? null : new ReportViolation(
                    why.Property,
                    why.Expression,
                    why.Instance,
                    FormatSpanFile(why.Location?.File, baseDir, relPath),
                    why.Location?.Line,
                    why.Location?.Column,
                    why.Bindings),
                initState,
                trace.Select((s, idx) => new ReportTraceStep(
                    idx + 1,
                    s.Principal,
                    s.Node,
                    s.Action,
                    s.StateSummary,
                    FormatSpanFile(s.Location?.File, baseDir, relPath),
                    s.Location?.Line,
                    s.Location?.Column,
                    (s.Guards ?? []).Select(g => new ReportGuard(
                        g.Kind,
                        g.Expression,
                        g.Passed,
                        g.Bindings,
                        FormatSpanFile(g.Location?.File, baseDir, relPath),
                        g.Location?.Line)).ToList(),
                    (s.Changes ?? []).Select(c => new ReportStateChange(c.Kind, c.Path, c.Before, c.After)).ToList()
                )).ToList());
        }

        MutationReport? mutationReport = certResult.Mutations;
        if (runMutate && certResult.Passed && mutationReport is null && spec.Verifications.Count > 0)
        {
            try
            {
                mutationReport = MutationTester.Run(spec);
            }
            catch
            {
                // Leave mutation null if mutation runner errors out on an unsupported construct.
            }
        }

        ReportMutationSummary? mutationSummary = null;
        if (mutationReport is not null)
        {
            mutationSummary = new ReportMutationSummary(
                mutationReport.Complete,
                mutationReport.Score,
                mutationReport.TotalMutants,
                mutationReport.Killed,
                mutationReport.Survived,
                mutationReport.Inconclusive,
                mutationReport.ElapsedMs,
                mutationReport.Outcomes
                    .Where(o => o.Status == "survived")
                    .Select(o => new ReportMutantSurvivor(
                        o.Mutant.Id,
                        o.Mutant.Operator,
                        o.Mutant.Context,
                        o.Mutant.Original,
                        o.Mutant.Mutated,
                        o.Hint,
                        FormatSpanFile(o.Mutant.Location?.File, baseDir, relPath),
                        o.Mutant.Location?.Line))
                    .ToList());
        }
        else if (cert?.Mutation is { } certMut)
        {
            mutationSummary = new ReportMutationSummary(
                certMut.Complete,
                certMut.Score,
                certMut.Total,
                certMut.Killed,
                certMut.Survived,
                certMut.Inconclusive,
                0,
                []);
        }

        int handlersCompleted = 0, handlersTotal = 0, branchesTaken = 0, branchesTotal = 0, rowsHit = 0, rowsTotal = 0;
        var reductions = new List<string>();
        var warnings = new List<string>();
        foreach (var (_, mr) in modelReports)
        {
            if (mr.Coverage is { } mc)
            {
                handlersCompleted += mc.HandlersCompleted;
                handlersTotal += mc.HandlersTotal;
                branchesTaken += mc.BranchesTaken;
                branchesTotal += mc.BranchesTotal;
                rowsHit += mc.DecisionRowsHit;
                rowsTotal += mc.DecisionRowsTotal;
            }
            if (mr.Reductions is not null) reductions.AddRange(mr.Reductions);
            if (mr.Warnings is not null) warnings.AddRange(mr.Warnings);
        }

        List<ReportProperty> reportProperties;
        List<ReportEngine> reportEngines;
        List<ReportBounds> reportBounds;
        ReportCoverage? coverage;

        if (cert is not null)
        {
            reportProperties = cert.Properties?.OfType<ProofPropertyResult>().Select(p => new ReportProperty(
                p.Verify, p.Name, p.Kind, p.Result, p.Engine, p.Scope, p.FuzzValidated, p.TriggerCount, p.Detail)).ToList() ?? [];
            reportEngines = cert.Engines?.OfType<ProofEngineRun>().Select(e => new ReportEngine(
                e.Name, e.Required, e.Completed, e.Passed, e.Exhaustive, e.StatesExplored, e.TransitionsExplored,
                e.DecisionsChecked, e.DecisionsSkipped, e.FuzzValidatedFragment, e.Detail)).ToList() ?? [];
            reportBounds = cert.Bounds?.OfType<ProofBoundsRecord>().Select(b => new ReportBounds(
                b.Verify, b.Bounds, b.ExternalEmits, b.AutoDomains, b.DerivedDomains, b.ActorKeyCounts, b.Reductions, b.LimitsHit)).ToList() ?? [];
            coverage = cert.Coverage is { } cov
                ? new ReportCoverage(
                    cov.VerifyBlocks,
                    cov.PropertiesChecked,
                    cov.PropertiesProved,
                    cov.ExploredStates,
                    cov.TransitionsExplored,
                    cov.DecisionsTotal,
                    cov.DecisionsProved,
                    cov.DecisionsSkipped,
                    cov.Truncated,
                    cov.VacuousProperties?.ToList() ?? [],
                    cov.UnreachableHandlers?.ToList() ?? [],
                    handlersCompleted,
                    handlersTotal,
                    branchesTaken,
                    branchesTotal,
                    rowsHit,
                    rowsTotal,
                    reductions.Distinct(StringComparer.Ordinal).ToList(),
                    warnings.Distinct(StringComparer.Ordinal).ToList())
                : null;
        }
        else if (modelReports.Count > 0)
        {
            const string handlerNeverExercisedPrefix = "Coverage: handler never exercised: ";
            var partialProps = new List<ProofPropertyResult>();
            var partialBounds = new List<ProofBoundsRecord>();
            var partialUnreachable = new List<string>();
            int totalStates = 0, totalTransitions = 0;
            bool anyTruncated = false;

            foreach (var (verifyDecl, mr) in modelReports)
            {
                totalStates += mr.ExploredStates;
                totalTransitions += mr.TransitionsExplored;
                anyTruncated |= mr.FailureKind == "StateLimitExceeded" || !mr.ExploredAllStates;
                partialBounds.Add(ProofCertifier.DescribeBounds(verifyDecl, mr));
                if (mr.Coverage is not null)
                {
                    partialProps.AddRange(ProofCertifier.BoundedResults(verifyDecl, mr));
                    partialUnreachable.AddRange((mr.Coverage.Findings ?? [])
                        .Where(f => f.StartsWith(handlerNeverExercisedPrefix, StringComparison.Ordinal))
                        .Select(f => $"{verifyDecl.Name}: {f[handlerNeverExercisedPrefix.Length..]}"));
                }
            }

            var partialVacuous = partialProps
                .Where(p => p.Result == ProofPropertyResults.Vacuous)
                .Select(p => $"{p.Verify}.{p.Name}")
                .ToList();

            reportProperties = partialProps.Select(p => new ReportProperty(
                p.Verify, p.Name, p.Kind, p.Result, p.Engine, p.Scope, p.FuzzValidated, p.TriggerCount, p.Detail)).ToList();
            reportBounds = partialBounds.Select(b => new ReportBounds(
                b.Verify, b.Bounds, b.ExternalEmits, b.AutoDomains, b.DerivedDomains, b.ActorKeyCounts, b.Reductions, b.LimitsHit)).ToList();
            reportEngines =
            [
                new ReportEngine(
                    "bfs",
                    true,
                    true,
                    false,
                    modelReports.All(m => m.Report.ExploredAllStates),
                    totalStates,
                    totalTransitions,
                    0,
                    0,
                    null,
                    "partial evidence captured before model-checking failure")
            ];
            coverage = new ReportCoverage(
                modelReports.Count,
                partialProps.Count,
                partialProps.Count(p => p.Result == ProofPropertyResults.Proved),
                totalStates,
                totalTransitions,
                0,
                0,
                0,
                anyTruncated,
                partialVacuous,
                partialUnreachable,
                handlersCompleted,
                handlersTotal,
                branchesTaken,
                branchesTotal,
                rowsHit,
                rowsTotal,
                reductions.Distinct(StringComparer.Ordinal).ToList(),
                warnings.Distinct(StringComparer.Ordinal).ToList());
        }
        else
        {
            reportProperties = [];
            reportEngines = [];
            reportBounds = [];
            coverage = null;
        }

        bool passed = certResult.Passed;
        string tier = passed && cert is not null ? cert.Tier : "failed";
        string stage = passed ? "verified"
            : staticDiags.Any(d => d.Severity == "ERROR") ? "static"
            : certResult.FailedModel is not null ? "model"
            : certResult.FailedInduction is not null ? "induction"
            : failures.Any(f => f.StartsWith("[SMT FAIL]", StringComparison.Ordinal)) ? "smt"
            : failures.Any(f => f.StartsWith("[ASSURANCE", StringComparison.Ordinal)) ? "assurance"
            : "verify";

        string status;
        if (expectedFail)
        {
            if (!passed)
            {
                status = "expected_fail";
            }
            else
            {
                status = "unexpected_pass";
                failures.Add("Spec was marked --expected-fail, but verification passed unexpectedly.");
            }
        }
        else if (!passed)
        {
            status = "failed";
        }
        else if (strict && tier != ProofTiers.StrictFormal)
        {
            status = "failed";
            failures.Add($"--strict requires strict_formal, but spec achieved '{tier}'.");
        }
        else
        {
            status = tier;
        }

        sw.Stop();
        return new ReportSpecEntry
        {
            Path = relPath,
            OrgName = spec.Name,
            OrgVersion = spec.Version,
            AssuranceName = spec.Assurance?.Name,
            ContractSha256 = contractHash,
            LawSha256 = lawHash,
            IrSha256 = cert?.IrSha256,
            AbstractionSha256 = cert?.AbstractionSha256,
            Status = status,
            Tier = tier,
            Stage = stage,
            Exhaustive = cert?.Exhaustive ?? false,
            ExpectedFail = expectedFail,
            ElapsedMs = sw.ElapsedMilliseconds,
            Actors = spec.Actors.Count,
            Agents = spec.Agents.Count,
            Decisions = spec.Decisions.Count,
            VerifyBlocks = spec.Verifications.Count,
            Failures = failures,
            StrictFormalBlockers = blockers,
            Diagnostics = staticDiags,
            Coverage = coverage,
            Mutation = mutationSummary,
            Properties = reportProperties,
            Engines = reportEngines,
            Bounds = reportBounds,
            Counterexample = counterexample,
            Topology = topology
        };
    }

    private static ReportSummary BuildSummary(IReadOnlyList<ReportSpecEntry> entries, long elapsedMs)
    {
        int strictFormal = entries.Count(e => e.Status == "strict_formal");
        int devBfs = entries.Count(e => e.Status == "dev_bfs");
        int expectedFail = entries.Count(e => e.Status == "expected_fail");
        int libraries = entries.Count(e => e.Status == "library");
        int failed = entries.Count(e => e.Status is "failed" or "unexpected_pass");
        int propsChecked = entries.Sum(e => e.Coverage?.PropertiesChecked ?? 0);
        int propsProved = entries.Sum(e => e.Coverage?.PropertiesProved ?? 0);
        long statesExplored = entries.Sum(e => (long)(e.Coverage?.ExploredStates ?? 0));
        long transitionsExplored = entries.Sum(e => (long)(e.Coverage?.TransitionsExplored ?? 0));
        var scores = entries.Where(e => e.Mutation?.Score is not null).Select(e => e.Mutation!.Score!.Value).ToList();
        double? avgMutation = scores.Count > 0 ? Math.Round(scores.Average(), 1) : null;

        return new ReportSummary(
            entries.Count,
            strictFormal,
            devBfs,
            expectedFail,
            libraries,
            failed,
            propsChecked,
            propsProved,
            statesExplored,
            transitionsExplored,
            avgMutation,
            elapsedMs);
    }

    private static IReadOnlyList<ReportHistoryEntry> UpdateHistory(string? historyPath, VerificationReportDocument doc)
    {
        var list = new List<ReportHistoryEntry>();
        if (!string.IsNullOrWhiteSpace(historyPath) && File.Exists(historyPath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<List<ReportHistoryEntry>>(File.ReadAllText(historyPath), JsonOptions);
                if (existing is not null) list.AddRange(existing);
            }
            catch
            {
                // Ignore corrupt history file and start fresh.
            }
        }

        var current = new ReportHistoryEntry(
            doc.GeneratedAt,
            doc.Repository.Commit,
            doc.Repository.Branch,
            doc.Repository.RunUrl,
            doc.Summary.TotalSpecs,
            doc.Summary.StrictFormal,
            doc.Summary.DevBfs,
            doc.Summary.ExpectedFail,
            doc.Summary.Failed,
            doc.Summary.PropertiesProved,
            doc.Summary.StatesExplored,
            doc.Summary.AverageMutationScore,
            doc.Summary.ElapsedMs);

        if (!string.IsNullOrWhiteSpace(current.Commit))
            list.RemoveAll(h => string.Equals(h.Commit, current.Commit, StringComparison.OrdinalIgnoreCase));
        list.Add(current);
        if (list.Count > 100)
            list = list.Skip(list.Count - 100).ToList();

        if (!string.IsNullOrWhiteSpace(historyPath))
        {
            EnsureParentDir(historyPath);
            File.WriteAllText(historyPath, JsonSerializer.Serialize(list, JsonOptions), Utf8NoBom);
        }

        return list;
    }

    private static void WriteDashboard(string outDir, VerificationReportDocument doc, IReadOnlyList<ReportHistoryEntry> history)
    {
        Directory.CreateDirectory(outDir);
        var reportJson = JsonSerializer.Serialize(doc, JsonOptions);
        var historyJson = JsonSerializer.Serialize(history, JsonOptions);
        File.WriteAllText(Path.Combine(outDir, "report.json"), reportJson, Utf8NoBom);
        File.WriteAllText(Path.Combine(outDir, "history.json"), historyJson, Utf8NoBom);

        var template = LoadEmbeddedDashboardHtml();
        // Escape </script> sequences so embedded JSON is always safe inside <script type="application/json">.
        var safeReport = reportJson.Replace("</", "<\\/", StringComparison.Ordinal);
        var safeHistory = historyJson.Replace("</", "<\\/", StringComparison.Ordinal);
        var html = template
            .Replace("/*__AORG_REPORT_JSON__*/", safeReport, StringComparison.Ordinal)
            .Replace("/*__AORG_HISTORY_JSON__*/", safeHistory, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(outDir, "index.html"), html, Utf8NoBom);
    }

    private static string LoadEmbeddedDashboardHtml()
    {
        var asm = typeof(ReportCommand).Assembly;
        using var stream = asm.GetManifestResourceStream("verification-dashboard/index.html")
            ?? throw new InvalidOperationException("Embedded resource 'verification-dashboard/index.html' was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static string BuildSarif(VerificationReportDocument doc)
    {
        var results = new List<object>();
        foreach (var spec in doc.Specs)
        {
            if (spec.ExpectedFail && spec.Status == "expected_fail")
                continue;

            foreach (var diag in spec.Diagnostics)
            {
                results.Add(SarifResult(
                    diag.Code,
                    diag.Severity == "ERROR" ? "error" : "warning",
                    diag.Message,
                    diag.File ?? spec.Path,
                    diag.Line,
                    diag.Column));
            }

            if (spec.Counterexample is { } cx)
            {
                var line = cx.Violation?.Line ?? cx.Steps.LastOrDefault(s => s.Line is not null)?.Line;
                var file = cx.Violation?.File ?? spec.Path;
                var msg = $"[{cx.FailureKind}] {cx.ViolatedProperty ?? cx.VerifyName}" +
                          (cx.Violation is not null ? $": {cx.Violation.Expression}" : "");
                results.Add(SarifResult($"AORG_MODEL_{cx.FailureKind ?? "FAIL"}", "error", msg, file, line, cx.Violation?.Column));
            }
            else if (spec.Status is "failed" or "unexpected_pass" && spec.Diagnostics.All(d => d.Severity != "ERROR"))
            {
                foreach (var failure in spec.Failures)
                    results.Add(SarifResult("AORG_VERIFY_FAIL", "error", failure, spec.Path, 1, 1));
            }

            if (spec.Coverage is { VacuousProperties.Count: > 0 } cov)
            {
                foreach (var vac in cov.VacuousProperties)
                    results.Add(SarifResult("AORG_VACUOUS", "warning", $"Vacuous property: {vac}", spec.Path, 1, 1));
            }

            if (spec.Mutation is { Survivors.Count: > 0 } mut)
            {
                foreach (var s in mut.Survivors)
                    results.Add(SarifResult(
                        $"AORG_MUTANT_{s.Operator}",
                        "warning",
                        $"Surviving mutant ({s.Operator}) in {s.Context}: `{s.Original}` -> `{s.Mutated}`" +
                        (string.IsNullOrEmpty(s.Hint) ? "" : $" ({s.Hint})"),
                        s.File ?? spec.Path,
                        s.Line,
                        null));
            }
        }

        var sarif = new Dictionary<string, object?>
        {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["tool"] = new Dictionary<string, object?>
                    {
                        ["driver"] = new Dictionary<string, object?>
                        {
                            ["name"] = "auto-org",
                            ["version"] = doc.Verifier.Version,
                            ["informationUri"] = "https://github.com/danielgerlag/auto-org"
                        }
                    },
                    ["results"] = results
                }
            }
        };

        return JsonSerializer.Serialize(sarif, JsonOptions);
    }

    private static object SarifResult(string ruleId, string level, string message, string uri, int? line, int? col)
    {
        var region = line is > 0
            ? new Dictionary<string, object?> { ["startLine"] = line.Value, ["startColumn"] = col is > 0 ? col.Value : 1 }
            : null;
        var physLoc = new Dictionary<string, object?>
        {
            ["artifactLocation"] = new Dictionary<string, object?> { ["uri"] = NormalizePath(uri) }
        };
        if (region is not null) physLoc["region"] = region;

        return new Dictionary<string, object?>
        {
            ["ruleId"] = ruleId,
            ["level"] = level,
            ["message"] = new Dictionary<string, object?> { ["text"] = message },
            ["locations"] = new object[]
            {
                new Dictionary<string, object?> { ["physicalLocation"] = physLoc }
            }
        };
    }

    public static string BuildMarkdownSummary(VerificationReportDocument doc)
    {
        var sb = new StringBuilder();
        var s = doc.Summary;
        var statusIcon = s.Failed == 0 ? "✅" : "❌";
        sb.AppendLine($"## {statusIcon} auto-org Verification Report");
        sb.AppendLine();
        sb.AppendLine($"| Total Specs | Strict Formal | Dev BFS | Expected Fail | Failed | Properties Proved | States Explored | Duration |");
        sb.AppendLine($"| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        sb.AppendLine($"| **{s.TotalSpecs}** | {s.StrictFormal} | {s.DevBfs} | {s.ExpectedFail} | {s.Failed} | {s.PropertiesProved}/{s.PropertiesChecked} | {s.StatesExplored:N0} | {s.ElapsedMs}ms |");
        sb.AppendLine();

        sb.AppendLine("| Spec | Org | Status | Properties | States | Mutation | Time |");
        sb.AppendLine("| :--- | :--- | :--- | ---: | ---: | ---: | ---: |");
        foreach (var e in doc.Specs)
        {
            var badge = e.Status switch
            {
                "strict_formal" => "`strict_formal` ✅",
                "dev_bfs" => "`dev_bfs` 🔵",
                "expected_fail" => "`expected_fail` 🟡",
                "library" => "`library` ⚪",
                _ => $"`{e.Status}` ❌"
            };
            var props = e.Coverage is { } cov ? $"{cov.PropertiesProved}/{cov.PropertiesChecked}" : "—";
            var states = e.Coverage is { } cov2 ? cov2.ExploredStates.ToString("N0", CultureInfo.InvariantCulture) : "—";
            var mut = e.Mutation?.Score is double sc ? $"{sc:0.#}%" : "—";
            var org = string.IsNullOrEmpty(e.OrgName) ? "—" : $"`{e.OrgName}`";
            sb.AppendLine($"| `{e.Path}` | {org} | {badge} | {props} | {states} | {mut} | {e.ElapsedMs}ms |");
        }

        var failures = doc.Specs.Where(e => e.Status is "failed" or "unexpected_pass").ToList();
        if (failures.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Failures");
            foreach (var f in failures)
            {
                var detail = string.Join("; ", f.Failures).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
                sb.AppendLine($"- **`{f.Path}`** ({f.Stage}): {detail}");
            }
        }

        return sb.ToString();
    }

    internal static List<string> DiscoverSpecs(string baseDir, IReadOnlyList<string> inputs, IReadOnlyList<string> excludes)
    {
        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var found = new HashSet<string>(pathComparer);
        foreach (var raw in inputs)
        {
            var hasGlob = raw.Contains('*') || raw.Contains('?');
            if (!hasGlob)
            {
                var candidate = Path.IsPathRooted(raw) ? raw : Path.Combine(baseDir, raw);
                if (File.Exists(candidate))
                {
                    if (candidate.EndsWith(".aorg", StringComparison.OrdinalIgnoreCase))
                        found.Add(Path.GetFullPath(candidate));
                    continue;
                }
                if (Directory.Exists(candidate))
                {
                    foreach (var file in EnumerateAorgFiles(candidate))
                        found.Add(Path.GetFullPath(file));
                    continue;
                }
            }

            // Treat as glob relative to baseDir
            foreach (var file in EnumerateAorgFiles(baseDir))
            {
                var rel = NormalizePath(Path.GetRelativePath(baseDir, file));
                if (MatchesGlob(rel, raw))
                    found.Add(Path.GetFullPath(file));
            }
        }

        return found
            .Where(full =>
            {
                var rel = NormalizePath(Path.GetRelativePath(baseDir, full));
                return !excludes.Any(pattern => MatchesGlob(rel, pattern));
            })
            .OrderBy(full => NormalizePath(Path.GetRelativePath(baseDir, full)), StringComparer.Ordinal)
            .ToList();
    }

    private static IEnumerable<string> EnumerateAorgFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.aorg"); }
            catch { continue; }
            foreach (var f in files) yield return f;

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }
            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (!SkippedDirectories.Contains(name))
                    stack.Push(sub);
            }
        }
    }

    internal static bool MatchesGlob(string path, string pattern)
    {
        var normPath = NormalizePath(path).TrimStart('/');
        var normPat = NormalizePath(pattern).TrimStart('/');
        if (normPat.StartsWith("./", StringComparison.Ordinal))
            normPat = normPat[2..];

        var sb = new StringBuilder("^");
        for (int i = 0; i < normPat.Length; i++)
        {
            if (normPat[i] == '*')
            {
                if (i + 1 < normPat.Length && normPat[i + 1] == '*')
                {
                    if (i + 2 < normPat.Length && normPat[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (normPat[i] == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(normPat[i].ToString()));
            }
        }
        sb.Append('$');
        return Regex.IsMatch(normPath, sb.ToString(), RegexOptions.IgnoreCase);
    }

    private static (int? Line, int? Col) TryExtractLineCol(string message)
    {
        var m = Regex.Match(message, @"line\s+(\d+)(?:[,\s:]+col(?:umn)?\s*(\d+))?", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var line))
        {
            int? col = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var c) ? c : null;
            return (line, col);
        }
        var m2 = Regex.Match(message, @":(\d+):(\d+)");
        if (m2.Success && int.TryParse(m2.Groups[1].Value, out var l2) && int.TryParse(m2.Groups[2].Value, out var c2))
            return (l2, c2);
        return (null, null);
    }

    private static ReportRepositoryInfo ResolveRepositoryMetadata(
        string baseDir, string? repo, string? commit, string? branch, string? runUrl)
    {
        repo ??= Environment.GetEnvironmentVariable("GITHUB_REPOSITORY");
        commit ??= Environment.GetEnvironmentVariable("GITHUB_SHA");
        branch ??= Environment.GetEnvironmentVariable("GITHUB_REF_NAME");
        if (string.IsNullOrWhiteSpace(runUrl))
        {
            var server = Environment.GetEnvironmentVariable("GITHUB_SERVER_URL");
            var runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
            if (!string.IsNullOrWhiteSpace(server) && !string.IsNullOrWhiteSpace(repo) && !string.IsNullOrWhiteSpace(runId))
                runUrl = $"{server.TrimEnd('/')}/{repo}/actions/runs/{runId}";
        }

        if (string.IsNullOrWhiteSpace(commit))
            commit = TryGit(baseDir, "rev-parse HEAD");
        if (string.IsNullOrWhiteSpace(branch))
            branch = TryGit(baseDir, "rev-parse --abbrev-ref HEAD");
        if (string.IsNullOrWhiteSpace(repo))
        {
            var remote = TryGit(baseDir, "config --get remote.origin.url");
            if (!string.IsNullOrWhiteSpace(remote))
            {
                var m = Regex.Match(remote, @"github\.com[:/]([^/\s]+/[^/\s.]+?)(?:\.git)?$", RegexOptions.IgnoreCase);
                if (m.Success) repo = m.Groups[1].Value;
            }
        }

        return new ReportRepositoryInfo(repo, commit, branch, runUrl);
    }

    private static string? TryGit(string workingDir, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            return p.ExitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSpanFile(string? spanFile, string baseDir, string fallbackRelPath)
    {
        if (string.IsNullOrWhiteSpace(spanFile)) return fallbackRelPath;
        try
        {
            var full = Path.GetFullPath(spanFile);
            var fullBase = Path.GetFullPath(baseDir);
            var baseWithSep = fullBase.EndsWith(Path.DirectorySeparatorChar)
                ? fullBase
                : fullBase + Path.DirectorySeparatorChar;
            if (full.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
                return NormalizePath(Path.GetRelativePath(fullBase, full));
        }
        catch { }
        return NormalizePath(spanFile);
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    private static void EnsureParentDir(string filePath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    private static bool TryTakeValue(string[] args, ref int index, string flag, TextWriter stderr, out string? value)
    {
        if (index + 1 >= args.Length)
        {
            stderr.WriteLine($"Missing value for {flag}.");
            value = null;
            return false;
        }
        value = args[++index];
        return true;
    }
}

public sealed record VerificationReportDocument(
    string Schema,
    string GeneratedAt,
    ReportVerifierInfo Verifier,
    ReportRepositoryInfo Repository,
    ReportSummary Summary,
    IReadOnlyList<ReportSpecEntry> Specs);

public sealed record ReportVerifierInfo(string Tool, string Version, string Backend, bool MutationEnabled, bool StrictMode);

public sealed record ReportRepositoryInfo(string? Name, string? Commit, string? Branch, string? RunUrl);

public sealed record ReportSummary(
    int TotalSpecs,
    int StrictFormal,
    int DevBfs,
    int ExpectedFail,
    int Libraries,
    int Failed,
    int PropertiesChecked,
    int PropertiesProved,
    long StatesExplored,
    long TransitionsExplored,
    double? AverageMutationScore,
    long ElapsedMs);

public sealed record ReportHistoryEntry(
    string GeneratedAt,
    string? Commit,
    string? Branch,
    string? RunUrl,
    int TotalSpecs,
    int StrictFormal,
    int DevBfs,
    int ExpectedFail,
    int Failed,
    int PropertiesProved,
    long StatesExplored,
    double? AverageMutationScore,
    long ElapsedMs);

public sealed record ReportSpecEntry
{
    public required string Path { get; init; }
    public string? OrgName { get; init; }
    public string? OrgVersion { get; init; }
    public string? AssuranceName { get; init; }
    public string? ContractSha256 { get; init; }
    public string? LawSha256 { get; init; }
    public string? IrSha256 { get; init; }
    public string? AbstractionSha256 { get; init; }
    public required string Status { get; init; }
    public required string Tier { get; init; }
    public required string Stage { get; init; }
    public bool Exhaustive { get; init; }
    public bool ExpectedFail { get; init; }
    public long ElapsedMs { get; init; }
    public int Actors { get; init; }
    public int Agents { get; init; }
    public int Decisions { get; init; }
    public int VerifyBlocks { get; init; }
    public IReadOnlyList<string> Failures { get; init; } = [];
    public IReadOnlyList<string> StrictFormalBlockers { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];
    public IReadOnlyList<ReportDiagnostic> Diagnostics { get; init; } = [];
    public ReportCoverage? Coverage { get; init; }
    public ReportMutationSummary? Mutation { get; init; }
    public IReadOnlyList<ReportProperty> Properties { get; init; } = [];
    public IReadOnlyList<ReportEngine> Engines { get; init; } = [];
    public IReadOnlyList<ReportBounds> Bounds { get; init; } = [];
    public ReportCounterexample? Counterexample { get; init; }
    public object? Topology { get; init; }
}

public sealed record ReportDiagnostic(string Severity, string Code, string Message, string? File, int? Line, int? Column);

public sealed record ReportCoverage(
    int VerifyBlocks,
    int PropertiesChecked,
    int PropertiesProved,
    int ExploredStates,
    int TransitionsExplored,
    int DecisionsTotal,
    int DecisionsProved,
    int DecisionsSkipped,
    bool Truncated,
    IReadOnlyList<string> VacuousProperties,
    IReadOnlyList<string> UnreachableHandlers,
    int HandlersCompleted,
    int HandlersTotal,
    int BranchesTaken,
    int BranchesTotal,
    int DecisionRowsHit,
    int DecisionRowsTotal,
    IReadOnlyList<string> Reductions,
    IReadOnlyList<string> Warnings);

public sealed record ReportProperty(
    string Verify,
    string Name,
    string Kind,
    string Result,
    string Engine,
    string? Scope,
    bool? FuzzValidated,
    int? TriggerCount,
    string? Detail);

public sealed record ReportEngine(
    string Name,
    bool Required,
    bool Completed,
    bool Passed,
    bool Exhaustive,
    int StatesExplored,
    int TransitionsExplored,
    int DecisionsChecked,
    int DecisionsSkipped,
    bool? FuzzValidatedFragment,
    string? Detail);

public sealed record ReportBounds(
    string Verify,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Bounds,
    IReadOnlyList<string> ExternalEmits,
    bool AutoDomains,
    IReadOnlyDictionary<string, string>? DerivedDomains,
    IReadOnlyDictionary<string, int>? ActorKeyCounts,
    IReadOnlyList<string>? Reductions,
    IReadOnlyList<string>? LimitsHit);

public sealed record ReportMutationSummary(
    bool Complete,
    double? Score,
    int TotalMutants,
    int Killed,
    int Survived,
    int Inconclusive,
    long ElapsedMs,
    IReadOnlyList<ReportMutantSurvivor> Survivors);

public sealed record ReportMutantSurvivor(
    int Id,
    string Operator,
    string Context,
    string Original,
    string Mutated,
    string? Hint,
    string? File,
    int? Line);

public sealed record ReportCounterexample(
    string VerifyName,
    string? FailureKind,
    string? ViolatedProperty,
    int? LoopStartIndex,
    ReportViolation? Violation,
    TraceState? InitialState,
    IReadOnlyList<ReportTraceStep> Steps);

public sealed record ReportViolation(
    string Property,
    string Expression,
    string? Instance,
    string? File,
    int? Line,
    int? Column,
    IReadOnlyDictionary<string, string> Bindings);

public sealed record ReportTraceStep(
    int Step,
    string Principal,
    string? Node,
    string Action,
    string StateSummary,
    string? File,
    int? Line,
    int? Column,
    IReadOnlyList<ReportGuard> Guards,
    IReadOnlyList<ReportStateChange> Changes);

public sealed record ReportGuard(
    string Kind,
    string Expression,
    bool Passed,
    IReadOnlyDictionary<string, string> Bindings,
    string? File,
    int? Line);

public sealed record ReportStateChange(string Kind, string Path, string? Before, string? After);
