using System.Globalization;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Visualizer;

namespace AutoOrg.Cli;

public static class AorgCliRunner
{
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return 0;
        }

        try
        {
            var cmd = args[0].ToLowerInvariant();
            var rest = args[1..];
            return cmd switch
            {
                "verify" => await CmdVerifyAsync(rest, stdout, stderr),
                "build" => await CmdBuildAsync(rest, stdout, stderr),
                "fetch" => await CmdFetchAsync(rest, stdout, stderr, ct),
                "skill" => await CmdSkillAsync(rest, stdout, stderr, ct),
                "contracts" => await CmdContractsAsync(rest, stdout, stderr),
                "diff" => await CmdDiffAsync(rest, stdout, stderr),
                "conformance" => await CmdConformanceAsync(rest, stdout, stderr),
                "replay" => await CmdReplayAsync(rest, stdout, stderr),
                "curate" => await CmdCurateAsync(rest, stdout, stderr),
                "learn" => await CmdLearnAsync(rest, stdout, stderr),
                "shadow-report" => await CmdShadowReportAsync(rest, stdout, stderr),
                "simulate" => await CmdSimulateAsync(rest, stdout, stderr),
                "certify" => await CmdCertifyAsync(rest, stdout, stderr, ct),
                "init" => await CmdInitAsync(rest, stdout, stderr),
                "run" => await CmdRunAsync(rest, stdout, stderr, ct),
                "viz" => await CmdVizAsync(rest, stdout, stderr, ct),
                "lsp" => await CmdLspAsync(ct),
                _ => UnknownCommand(cmd, stderr)
            };
        }
        catch (OperationCanceledException)
        {
            stdout.WriteLine("\nCancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static int UnknownCommand(string cmd, TextWriter stderr)
    {
        stderr.WriteLine($"Unknown command '{cmd}'. Run `aorg --help` for usage.");
        return 1;
    }

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine("""
            aorg 1.0.0 — Autonomous Organization Language CLI (Three-Plane Architecture)

            Commands:
              aorg verify <spec.aorg> [--emit-tla <dir>] [--backend bfs|tlc|apalache|z3]
                  Run static/taint analysis, continuous tunable interval proofs, assume-guarantee department composition, and model checking (BFS, TLA+ TLC, Apalache, or Z3 symbolic).

              aorg build <spec.aorg> [-o <bundle.orgir.json>] [--backend bfs|tlc|apalache|z3]
                  Verify spec and emit a proof-carrying Plane 1 OrgBundle (`dev_bfs` or `strict_formal` with `--backend tlc|apalache|z3`).

              aorg simulate <spec.aorg> [--world <Name>] [--runs N] [--seed N] [--bindings <aorg.dev.toml>] [--json]
                  Run deterministic seeded Monte Carlo world simulation against OrgStepKernel (p50/p95/p99 latency, human queue load, mean USD cost, SLA/budget breaches).

              aorg fetch <spec.aorg> [--update]
                  Resolve remote `github:` / `https:` imports and skills, pin commit SHAs + SHA-256 digests in `aorg.lock`, and populate `.aorg/cache/`.

              aorg skill add <github:...|https://...> [--dir <org-dir>] [--name <SkillName>]
                  Fetch and pin a single remote skill into `aorg.lock` and print its `.aorg` declaration snippet.

              aorg contracts <spec.aorg> --lang <csharp|python> [-o <output-file>]
                  Project Plane 2 zero-logic DTOs and typed tool/extern interfaces (zero logic codegen).

              aorg diff <old.aorg> <new.aorg>
                  Compare contract_sha256 & law_sha256 to classify safe hot-swap vs breaking contract redeploy.

              aorg conformance <spec.aorg> -o <vectors.json>
                  Export golden .NET OrgStepKernel conformance vectors for cross-language runtime parity.

              aorg replay <bundle.orgir.json> <trace.json>
                  Deterministically replay recorded envelopes through OrgStepKernel and verify invariants.

              aorg curate <spec.aorg> [--bindings <aorg.dev.toml>] [--store <MemName>] [--list | --approve <idx|all> | --reject <idx|all>]
                  Inspect quarantine-staged memory proposals with canonical diff preview and promote or reject entries.

              aorg learn <spec.aorg> --trace <flight.jsonl> --labels <eval.jsonl> [--learn <Name>] [--bindings <toml>] [--out <candidate.toml>] [--apply] [--approved-by <Role>]
                  Run bounded counterfactual replay optimization strictly inside proven tunable [min..max] intervals against a frozen evaluator.

              aorg shadow-report <shadow-diff.jsonl> [--json]
                  Summarize primary vs shadow turn divergences, decision deltas, and outbox intent diffs.

              aorg certify (--builtin dotnet | --adapter "<command>") [--suite <1-10|id>] [--json]
                  Run the 10-suite language-agnostic Runtime Certification Harness (TCK) against any auto-org runtime target.

              aorg run <spec.aorg> [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--auto-approve]
                  Execute scenarios for any .aorg spec in the terminal (via real Plane 3 tool plugin or --mock-tools).

              aorg viz <spec.aorg> [--port 5179] [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools]
                  Launch the interactive real-time SVG network visualizer (via real Plane 3 tool plugin or --mock-tools).
              aorg lsp
                  Start the stdio JSON-RPC 2.0 Language Server for VS Code (live diagnostics, go-to-definition, hover, outline, completion).

              aorg init <dir> --target <foundry|langgraph>
                  Scaffold a clean starter autonomous organization project.
            """);
    }

    private static async Task<int> CmdFetchAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg fetch <spec.aorg> [--update]"); return 1; }
        var specPath = args[0];
        bool forceUpdate = args.Contains("--update");

        var results = await RemoteSourceResolver.FetchAllForSpecAsync(specPath, forceUpdate, ct: ct);
        if (results.Count == 0)
        {
            stdout.WriteLine($"No remote `github:` or `https:` imports/skills declared in '{specPath}'.");
            return 0;
        }
        foreach (var r in results)
        {
            var tag = r.FromCache ? "CACHED " : "FETCHED";
            var commit = r.ResolvedCommit is not null ? $" commit={r.ResolvedCommit[..10]}" : "";
            stdout.WriteLine($"[{tag}] {r.Kind,-5} {r.Uri} -> sha256={r.ContentSha256[..12]}{commit}");
        }
        var lockPath = RemoteSourceResolver.GetLockfilePath(Path.GetDirectoryName(Path.GetFullPath(specPath))!);
        stdout.WriteLine($"Pinned {results.Count} remote artifact(s) in {lockPath}. `aorg verify` and `aorg build` now run 100% offline.");
        return 0;
    }

    private static async Task<int> CmdSkillAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length < 2 || !args[0].Equals("add", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine("Usage: aorg skill add <github:owner/repo/path@ref|https://...> [--dir <org-dir>] [--name <SkillName>]");
            return 1;
        }
        var uri = args[1];
        if (!RemoteSourceResolver.IsRemoteUri(uri))
        {
            stderr.WriteLine($"Expected a remote 'github:' or 'https://' URI, got '{uri}'.");
            return 1;
        }
        var targetDir = Path.GetFullPath(GetOption(args, "--dir") ?? Directory.GetCurrentDirectory());
        var skillName = GetOption(args, "--name") ?? InferSkillName(uri);
        var lockfile = RemoteSourceResolver.LoadLockfile(targetDir);
        using var http = RemoteSourceResolver.CreateDefaultHttpClient();
        var res = await RemoteSourceResolver.FetchSingleUriAsync(uri, "skill", targetDir, lockfile, forceUpdate: true, http, ct);
        RemoteSourceResolver.SaveLockfile(targetDir, lockfile);

        var commit = res.ResolvedCommit is not null ? $" (commit {res.ResolvedCommit[..10]})" : "";
        stdout.WriteLine($"Pinned skill '{skillName}' -> sha256={res.ContentSha256[..12]}{commit} in {RemoteSourceResolver.GetLockfilePath(targetDir)}");
        stdout.WriteLine("Add to your .aorg spec:");
        stdout.WriteLine($"  skill {skillName} {{");
        stdout.WriteLine($"    source: \"{uri}\"");
        stdout.WriteLine("  }");
        return 0;
    }

    private static string InferSkillName(string uri)
    {
        var body = uri.Split('@')[0].TrimEnd('/');
        var parts = body.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var raw = parts.LastOrDefault() ?? "RemoteSkill";
        if (raw.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
            raw = parts[^2];
        raw = Path.GetFileNameWithoutExtension(raw);
        var tokens = raw.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        var pascal = string.Concat(tokens.Select(t => char.ToUpperInvariant(t[0]) + (t.Length > 1 ? t[1..] : "")));
        return string.IsNullOrWhiteSpace(pascal) || !char.IsLetter(pascal[0]) ? "RemoteSkill" : pascal;
    }

    private static async Task<int> CmdVerifyAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg verify <spec.aorg> [--emit-tla <dir>] [--backend bfs|tlc|apalache|z3]"); return 1; }
        var specPath = args[0];
        var emitTlaDir = GetOption(args, "--emit-tla");
        var backend = (GetOption(args, "--backend") ?? "bfs").ToLowerInvariant();
        if (backend is not ("bfs" or "tlc" or "apalache" or "z3"))
        {
            stderr.WriteLine($"Unsupported --backend '{backend}'. Expected bfs, tlc, apalache, or z3.");
            return 1;
        }

        var spec = AorgParser.ParseFile(specPath);
        var (contractHash, lawHash) = OrgBundle.ComputeHashes(spec);
        stdout.WriteLine($"[PARSE]  {spec.Name} v{spec.Version} | contract={contractHash[..12]} | law={lawHash[..12]}");

        var diags = StaticAnalyzer.Analyze(spec);
        foreach (var d in diags)
            stdout.WriteLine($"  [{d.Severity}] {d.Code}: {d.Message}");
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            stderr.WriteLine("FAIL: Static analysis errors detected.");
            return 1;
        }
        stdout.WriteLine($"[STATIC] PASS ({diags.Count} warning(s))");

        var decProofs = DecisionIntervalProver.VerifyAll(spec);
        foreach (var dp in decProofs)
        {
            stdout.WriteLine($"[SMT]    {dp.DecisionName}.{dp.PropertyName}: {(dp.Proved ? "PROVED" : $"COUNTEREXAMPLE {dp.Counterexample}")}");
            if (!dp.Proved) return 1;
        }

        foreach (var v in spec.Verifications)
        {
            if (spec.Departments.Count > 0)
            {
                var comp = CompositionalVerifier.Verify(spec, v);
                foreach (var dr in comp.Departments)
                    stdout.WriteLine($"[DEPT]   {dr.DepartmentName}: {(dr.Passed ? "PASS" : $"FAIL ({dr.ViolatedProperty})")} (states={dr.ExploredStates}, transitions={dr.TransitionsExplored}, {dr.ElapsedMs}ms)");
                if (!comp.Passed)
                {
                    stderr.WriteLine($"FAIL: Compositional department verification failed (unmatched assumptions: {string.Join(", ", comp.UnmatchedAssumptions)}).");
                    return 1;
                }
                stdout.WriteLine($"[COMP]   PASS ({comp.Departments.Count} departments, total_states={comp.TotalExploredStates}, {comp.ElapsedMs}ms)");
            }

            var rep = OrgModelChecker.Verify(spec, v);
            stdout.WriteLine($"[MODEL]  {v.Name}: {(rep.Passed ? "PASS" : "FAIL")} (states={rep.ExploredStates}, transitions={rep.TransitionsExplored}, {rep.ElapsedMs}ms)");
            if (emitTlaDir is not null)
            {
                Directory.CreateDirectory(emitTlaDir);
                var tlaFile = Path.Combine(emitTlaDir, $"{spec.Name}_{v.Name}.tla");
                var cfgFile = Path.Combine(emitTlaDir, $"{spec.Name}_{v.Name}.cfg");
                var content = backend == "apalache"
                    ? SymbolicBackends.EmitTypedTlaModule(spec, v)
                    : TlaEmitter.EmitTlaModule(spec, v);
                await File.WriteAllTextAsync(tlaFile, content);
                await File.WriteAllTextAsync(cfgFile, TlaEmitter.EmitTlcConfig(spec, v));
                stdout.WriteLine($"[TLA+]   Emitted {tlaFile} + {cfgFile}");
            }
            if (!rep.Passed)
            {
                stderr.WriteLine($"VIOLATION: [{rep.FailureKind}] {rep.ViolatedProperty}");
                if (rep.CounterexampleTrace is not null)
                {
                    for (int i = 0; i < rep.CounterexampleTrace.Count; i++)
                        stderr.WriteLine($"  Step {i + 1}: [{rep.CounterexampleTrace[i].Principal}] {rep.CounterexampleTrace[i].Action}");
                }
                return 1;
            }
            if (backend == "tlc")
            {
                var tlc = TlcRunner.VerifyOrgSpec(spec, v, emitTlaDir);
                stdout.WriteLine($"[TLC]    {v.Name}: {(tlc.Passed ? "PASS" : "FAIL")} (generated={tlc.StatesGenerated}, distinct={tlc.DistinctStates}, {tlc.ElapsedMs}ms)");
                if (!tlc.Passed)
                {
                    stderr.WriteLine($"TLC VIOLATION: {tlc.ViolatedProperty}\n{tlc.RawOutput}");
                    return 1;
                }
            }
            else if (backend == "apalache")
            {
                var apa = SymbolicBackends.RunApalache(spec, v, emitTlaDir);
                stdout.WriteLine($"[APALACHE] {v.Name}: {(apa.Passed ? "PASS" : "FAIL")} ({apa.Summary}, {apa.ElapsedMs}ms)");
                if (!apa.Passed)
                {
                    stderr.WriteLine($"APALACHE FAIL: {apa.Summary}");
                    return 1;
                }
            }
            else if (backend == "z3")
            {
                var z3 = SymbolicBackends.RunZ3Symbolic(spec, v);
                stdout.WriteLine($"[Z3]     {v.Name}: {(z3.Passed ? "PASS" : "FAIL")} ({z3.Summary}, {z3.ElapsedMs}ms)");
                if (!z3.Passed)
                {
                    stderr.WriteLine($"Z3 FAIL: {z3.Summary}");
                    return 1;
                }
            }
        }

        stdout.WriteLine("[OK]     All verification checks passed.");
        return 0;
    }

    private static async Task<int> CmdBuildAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg build <spec.aorg> [-o <bundle.orgir.json>] [--backend bfs|tlc|apalache|z3]"); return 1; }
        var specPath = args[0];
        var outPath = GetOption(args, "-o") ?? Path.ChangeExtension(specPath, ".orgir.json");
        var backend = (GetOption(args, "--backend") ?? "bfs").ToLowerInvariant();
        if (backend is not ("bfs" or "tlc" or "apalache" or "z3"))
        {
            stderr.WriteLine($"Unsupported --backend '{backend}'. Expected bfs, tlc, apalache, or z3.");
            return 1;
        }

        var src = await File.ReadAllTextAsync(specPath);
        var spec = AorgParser.ParseFile(specPath);
        var diags = StaticAnalyzer.Analyze(spec);
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            foreach (var d in diags) stderr.WriteLine($"[{d.Severity}] {d.Code}: {d.Message}");
            return 1;
        }

        var decProofs = DecisionIntervalProver.VerifyAll(spec);
        if (decProofs.Any(p => !p.Proved))
        {
            foreach (var p in decProofs.Where(x => !x.Proved))
                stderr.WriteLine($"[SMT FAIL] {p.DecisionName}.{p.PropertyName}: {p.Counterexample}");
            return 1;
        }

        int totalStates = 0, totalTrans = 0;
        bool externalFormalVerified = backend == "tlc";
        var provedProps = new List<string>();
        foreach (var v in spec.Verifications)
        {
            if (spec.Departments.Count > 0)
            {
                var comp = CompositionalVerifier.Verify(spec, v);
                if (!comp.Passed)
                {
                    stderr.WriteLine($"[COMP FAIL] {v.Name}: unmatched assumptions [{string.Join(", ", comp.UnmatchedAssumptions)}]");
                    return 1;
                }
            }
            var rep = OrgModelChecker.Verify(spec, v);
            if (!rep.Passed)
            {
                stderr.WriteLine($"[MODEL FAIL] {v.Name}: {rep.ViolatedProperty}");
                return 1;
            }
            if (backend == "tlc")
            {
                var tlc = TlcRunner.VerifyOrgSpec(spec, v);
                if (!tlc.Passed)
                {
                    stderr.WriteLine($"[TLC FAIL] {v.Name}: {tlc.ViolatedProperty}");
                    return 1;
                }
                totalStates += tlc.DistinctStates;
                totalTrans += tlc.StatesGenerated;
            }
            else if (backend == "apalache")
            {
                var apa = SymbolicBackends.RunApalache(spec, v);
                if (!apa.Passed)
                {
                    stderr.WriteLine($"[APALACHE FAIL] {v.Name}: {apa.Summary}");
                    return 1;
                }
                externalFormalVerified = apa.UsedExternalSolver;
                totalStates += rep.ExploredStates;
                totalTrans += rep.TransitionsExplored;
            }
            else if (backend == "z3")
            {
                var z3 = SymbolicBackends.RunZ3Symbolic(spec, v);
                if (!z3.Passed)
                {
                    stderr.WriteLine($"[Z3 FAIL] {v.Name}: {z3.Summary}");
                    return 1;
                }
                externalFormalVerified = z3.UsedExternalSolver;
                totalStates += rep.ExploredStates;
                totalTrans += rep.TransitionsExplored;
            }
            else
            {
                totalStates += rep.ExploredStates;
                totalTrans += rep.TransitionsExplored;
            }
            provedProps.AddRange(v.Invariants.Select(i => i.Name));
            provedProps.AddRange(v.Temporals.Select(t => t.Name));
        }

        var tier = externalFormalVerified ? "strict_formal" : "dev_bfs";
        var prover = backend switch
        {
            "tlc" => "aorg/1.0.0+TLC",
            "apalache" => "aorg/1.0.0+Apalache",
            "z3" when externalFormalVerified => "aorg/1.0.0+Z3",
            _ => "aorg/1.0.0"
        };
        var attest = new ProofAttestation(tier, true, totalStates, totalTrans, provedProps, prover);
        var bundle = OrgBundle.Build(spec, src, attest);
        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(outPath, bundle.ToManifestJson());

        stdout.WriteLine($"Built verified OrgBundle -> {outPath}");
        stdout.WriteLine($"  contract_sha256: {bundle.ContractSha256}");
        stdout.WriteLine($"  law_sha256     : {bundle.LawSha256}");
        stdout.WriteLine($"  attestation    : {attest.Tier} ({totalStates} states, {provedProps.Count} properties)");
        return 0;
    }

    private static async Task<int> CmdContractsAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg contracts <spec.aorg> --lang <csharp|python> [-o <file>]"); return 1; }
        var specPath = args[0];
        var lang = (GetOption(args, "--lang") ?? "python").ToLowerInvariant();
        var outPath = GetOption(args, "-o");

        var spec = AorgParser.ParseFile(specPath);
        var code = lang switch
        {
            "python" or "py" => ContractCodeEmitter.EmitPythonContracts(spec),
            "csharp" or "cs" or "c#" => ContractCodeEmitter.EmitCSharpContracts(spec),
            _ => throw new ArgumentException($"Unsupported --lang '{lang}'. Use 'csharp' or 'python'.")
        };

        if (outPath is not null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(outPath, code);
            stdout.WriteLine($"Emitted {lang} Plane 2 zero-logic contracts -> {outPath}");
        }
        else
        {
            stdout.Write(code);
        }
        return 0;
    }

    private static async Task<int> CmdDiffAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 2) { stderr.WriteLine("Usage: aorg diff <old.aorg> <new.aorg>"); return 1; }
        var oldSrc = await File.ReadAllTextAsync(args[0]);
        var newSrc = await File.ReadAllTextAsync(args[1]);
        var oldSpec = AorgParser.ParseFile(args[0]);
        var newSpec = AorgParser.ParseFile(args[1]);
        var ok = new ProofAttestation("dev_bfs", true, 1, 1, [], "diff");
        var oldB = OrgBundle.Build(oldSpec, oldSrc, ok);
        var newB = OrgBundle.Build(newSpec, newSrc, ok);

        var cls = StateMigrator.ClassifyUpgrade(oldSpec, newSpec);
        stdout.WriteLine($"Old: {oldSpec.Name} v{oldSpec.Version} | contract={oldB.ContractSha256[..12]} | law={oldB.LawSha256[..12]}");
        stdout.WriteLine($"New: {newSpec.Name} v{newSpec.Version} | contract={newB.ContractSha256[..12]} | law={newB.LawSha256[..12]}");
        stdout.WriteLine($"Status: {cls.Classification} ({cls.Detail})");
        return 0;
    }

    private static Task<int> CmdSimulateAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg simulate <spec.aorg> [--world <Name>] [--runs N] [--seed N] [--bindings <aorg.dev.toml>] [--json]");
            return Task.FromResult(1);
        }
        var specPath = args[0];
        var worldName = GetOption(args, "--world");
        int? runsOverride = int.TryParse(GetOption(args, "--runs"), out var r) ? r : null;
        int? seedOverride = int.TryParse(GetOption(args, "--seed"), out var s) ? s : null;
        var bindingsPath = GetOption(args, "--bindings");
        bool asJson = args.Contains("--json");

        var spec = AorgParser.ParseFile(specPath);
        WorldDecl? world = null;
        if (worldName is not null)
        {
            world = spec.Worlds.FirstOrDefault(w => string.Equals(w.Name, worldName, StringComparison.Ordinal));
            if (world is null)
            {
                stderr.WriteLine($"World '{worldName}' not found. Available: {string.Join(", ", spec.Worlds.Select(w => w.Name))}");
                return Task.FromResult(1);
            }
        }

        IReadOnlyDictionary<string, double>? tunables = null;
        IReadOnlyDictionary<string, double>? toolCosts = null;
        if (bindingsPath is not null)
        {
            var cfg = OrgBindingsLoader.LoadFile(bindingsPath);
            tunables = cfg.Tunables;
            toolCosts = (cfg.Tools ?? new Dictionary<string, ToolBindingEntry>())
                .ToDictionary(kv => kv.Key, kv => kv.Value.CostUsdPerCall, StringComparer.Ordinal);
        }

        var report = WorldSimulator.Run(spec, world, runsOverride, seedOverride, tunables, toolCosts);
        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return Task.FromResult(0);
        }

        var slaPct = (report.SlaBreachRate * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        stdout.WriteLine($"[SIMULATE] {report.OrgName} | world={report.WorldName} | runs={report.Runs} | seed={report.Seed} | {report.ElapsedMs}ms");
        stdout.WriteLine($"  Latency (ms)   : p50={report.LatencyP50Ms.ToString("0.0", CultureInfo.InvariantCulture)} | p95={report.LatencyP95Ms.ToString("0.0", CultureInfo.InvariantCulture)} | p99={report.LatencyP99Ms.ToString("0.0", CultureInfo.InvariantCulture)}");
        stdout.WriteLine($"  Cost & Breaches: mean=${report.MeanCostUsd.ToString("0.0000", CultureInfo.InvariantCulture)} | approvals={report.TotalApprovalsRequested} | sla_breaches={report.SlaBreaches} ({slaPct}) | budget_breaches={report.BudgetBreaches}");
        if (report.HumanEscalationsByRole.Count > 0)
            stdout.WriteLine($"  Human Queue    : {string.Join(", ", report.HumanEscalationsByRole.Select(kv => $"{kv.Key}={kv.Value}"))}");
        if (report.DecisionCounts.Count > 0)
            stdout.WriteLine($"  Decisions      : {string.Join(", ", report.DecisionCounts.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        return Task.FromResult(0);
    }

    private static async Task<int> CmdConformanceAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg conformance <spec.aorg> -o <vectors.json>"); return 1; }
        var specPath = args[0];
        var outPath = GetOption(args, "-o") ?? Path.ChangeExtension(specPath, ".conformance.json");
        var src = await File.ReadAllTextAsync(specPath);
        var spec = AorgParser.ParseFile(specPath);
        var bundle = OrgBundle.Build(spec, src);
        var suite = ConformanceExporter.GenerateForSpec(bundle);
        await File.WriteAllTextAsync(outPath, ConformanceExporter.ToJson(suite));
        stdout.WriteLine($"Exported {suite.Vectors.Count} golden OrgStepKernel conformance vectors -> {outPath}");
        return 0;
    }

    private sealed record ReplayTraceEntry(
        string EnvelopeId,
        string CorrelationId,
        string Sender,
        string Target,
        string MsgType,
        Dictionary<string, object?> Payload,
        List<object?>? EffectResults = null);

    private static async Task<int> CmdReplayAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 2) { stderr.WriteLine("Usage: aorg replay <bundle.orgir.json> <trace.json|trace.jsonl>"); return 1; }
        var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(args[0]), ProofPolicy.DevBfs);
        var traceRaw = (await File.ReadAllTextAsync(args[1])).Trim();
        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        List<ReplayTraceEntry> entries;
        if (traceRaw.StartsWith('['))
        {
            entries = JsonSerializer.Deserialize<List<ReplayTraceEntry>>(traceRaw, jsonOpts) ?? [];
        }
        else
        {
            entries = [];
            foreach (var line in traceRaw.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                var item = JsonSerializer.Deserialize<ReplayTraceEntry>(trimmed, jsonOpts);
                if (item is not null) entries.Add(item);
            }
        }

        var kernel = new OrgStepKernel(bundle.Spec);
        var states = new Dictionary<string, ActorInstanceState>(StringComparer.Ordinal);
        var queue = new Queue<ReplayTraceEntry>(entries);
        int idx = 0;

        while (queue.Count > 0)
        {
            var entry = queue.Dequeue();
            idx++;
            var actor = bundle.Spec.Actors.First(a => a.Name == entry.Target);
            var normPayload = entry.Payload.ToDictionary(p => p.Key, p => UnwrapJson(p.Value), StringComparer.Ordinal);
            var key = actor.KeyBy is not null && normPayload.TryGetValue(actor.KeyBy.Name, out var kv) ? kv?.ToString() ?? entry.CorrelationId : entry.CorrelationId;
            var skey = $"{actor.Name}::{key}";
            if (!states.TryGetValue(skey, out var st)) st = ActorInstanceState.CreateInitial(actor);

            var normEnv = new OrgEnvelope(entry.EnvelopeId, entry.CorrelationId, entry.Sender, entry.Target, entry.MsgType, normPayload);
            var session = kernel.BeginTurn(actor, key, st, normEnv);
            var step = session.Advance();
            int effIdx = 0;
            while (step is NeedPreCommitEffect need)
            {
                if (entry.EffectResults is null || effIdx >= entry.EffectResults.Count)
                {
                    stderr.WriteLine($"  [{idx}] MISSING_EFFECT {skey}: recorded EffectResults required for {need.Effect.GetType().Name} (envelope={entry.EnvelopeId})");
                    return 1;
                }
                step = session.Resume(need.ContinuationId, UnwrapJson(entry.EffectResults[effIdx++]));
            }

            if (step is Committed c)
            {
                states[skey] = c.NewState;
                stdout.WriteLine($"  [{idx}] COMMIT {skey} on {entry.MsgType} -> outbox={c.Outbox.Count}");
                foreach (var unstashed in c.UnstashedToReplay)
                    queue.Enqueue(new ReplayTraceEntry(unstashed.EnvelopeId, unstashed.CorrelationId, unstashed.Sender, unstashed.Target, unstashed.MsgType,
                        new Dictionary<string, object?>(unstashed.Payload, StringComparer.Ordinal)));
            }
            else if (step is Stashed s)
            {
                states[skey] = s.UpdatedState;
                stdout.WriteLine($"  [{idx}] STASH  {skey} deferred {entry.EnvelopeId}");
            }
            else if (step is DuplicateEnvelopeIgnored)
            {
                stdout.WriteLine($"  [{idx}] DEDUP  {skey} ignored {entry.EnvelopeId}");
            }
            else if (step is ContractViolation cv)
            {
                stderr.WriteLine($"  [{idx}] VIOLATION {skey}: {cv.Code} {cv.Detail}");
                return 1;
            }
            else
            {
                stdout.WriteLine($"  [{idx}] {step.GetType().Name} {skey}");
            }
        }

        stdout.WriteLine($"Replayed {idx} envelope(s) with 0 invariant violations.");
        return 0;
    }

    private static async Task<int> CmdInitAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg init <dir> --target <foundry|langgraph>"); return 1; }
        var targetDir = args[0];
        var target = (GetOption(args, "--target") ?? "foundry").ToLowerInvariant();
        Directory.CreateDirectory(Path.Combine(targetDir, "specs"));
        Directory.CreateDirectory(Path.Combine(targetDir, "bindings"));

        const string starterSpec = """
            org StarterOrg version "0.1.0" {
              msg WorkRequest(req_id: Id, body: Str, amount: Int)
              msg WorkProposal(req_id: Id, summary: Str, amount: Int)
              msg ApprovalGranted(req_id: Id, role: Str, payload_hash: Hash)
              msg WorkDone(req_id: Id, amount: Int)

              tool ActionApi {
                effect: external_irreversible
                op execute_action(req_id: Id, amount: Int) -> Str
              }

              memory OrgRules : artifact { classification: Internal }
              memory_group WorkerContext { OrgRules: read }

              decision PolicyTier(amount: Int) -> Str by table(first) {
                when amount <= 100 => "Auto"
                when true          => "HumanReview"
              }

              role Lead { sla: 4h on_timeout -> default_reject }

              agent WorkerAgent {
                harness { model: tier("default-llm"), max_turns: 4 }
                memory_groups: [WorkerContext]
                tools: []
                decisions: [PolicyTier]
                receives: [WorkRequest]
                emits: [WorkProposal -> GateActor]
                escalates_to: Lead
                directive: "Analyze WorkRequest against OrgRules and emit WorkProposal to GateActor."
              }

              actor GateActor keyed_by(req_id: Id) {
                state { done: Bool = false amount: Int = 0 pending_amount: Int = 0 approvals: Set<Role> = {} }
                on r: WorkRequest from Client {
                  require !done
                  emit WorkRequest(req_id, r.body, r.amount) -> WorkerAgent
                }
                on p: WorkProposal from WorkerAgent {
                  require !done
                  let tier = decide PolicyTier(p.amount)
                  if tier == "Auto" {
                    done = true
                    amount = p.amount
                    call ActionApi.execute_action(req_id, p.amount)
                    emit WorkDone(req_id, p.amount) -> External
                  } else {
                    pending_amount = p.amount
                    request_approval {Lead} on_hash req_id
                  }
                }
                on sig: ApprovalGranted from Lead {
                  require !done && pending_amount > 0
                  approvals += sig.role
                  done = true
                  amount = pending_amount
                  call ActionApi.execute_action(req_id, pending_amount)
                  emit WorkDone(req_id, pending_amount) -> External
                }
              }

              policy Controls { deny agent(*) -> tool(ActionApi) }

              verify StarterProof {
                bounds { Id: {"R1"} amount: {50, 500} MaxMailboxes: {4} MaxAgentSteps: {2} }
                world_emit Client : WorkRequest -> GateActor
                invariant HighAmountRequiresLead:
                  always forall g in GateActor: (g.done && g.amount > 100) implies (Lead in g.approvals)
              }
            }
            """;

        const string starterBindings = """
            [foundry]
            endpoint = "https://your-foundry-account.cognitiveservices.azure.com"

            [models.tiers."default-llm"]
            provider = "foundry"
            deployment = "gpt-5.4-mini"
            protocol = "chat_completions"
            """;

        await File.WriteAllTextAsync(Path.Combine(targetDir, "specs", "org.aorg"), starterSpec);
        await File.WriteAllTextAsync(Path.Combine(targetDir, "bindings", "aorg.dev.toml"), starterBindings);

        if (target == "langgraph")
        {
            var spec = AorgParser.Parse(starterSpec);
            await File.WriteAllTextAsync(Path.Combine(targetDir, "contracts.py"), ContractCodeEmitter.EmitPythonContracts(spec));
        }

        stdout.WriteLine($"Initialized auto-org ({target}) starter project in {targetDir}");
        stdout.WriteLine($"  Next: aorg verify {Path.Combine(targetDir, "specs", "org.aorg")}");
        return 0;
    }

    private sealed class AutoApproveHandler : IHumanApprovalHandler
    {
        public Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest req, CancellationToken ct = default)
            => Task.FromResult(new HumanApprovalDecision(true, $"auto-{req.RoleName.ToLowerInvariant()}@local",
                $"Auto-approved {req.RoleName} gate on hash={req.BoundHash}"));
    }

    private sealed class AutoRejectHandler : IHumanApprovalHandler
    {
        public Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest req, CancellationToken ct = default)
            => Task.FromResult(new HumanApprovalDecision(false, $"auto-{req.RoleName.ToLowerInvariant()}@local",
                $"Rejected (pass --auto-approve or use `aorg viz` for interactive approval)"));
    }

    private static async Task<int> CmdRunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg run <spec.aorg> [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--auto-approve]"); return 1; }
        var specPath = args[0];
        var bindingsPath = GetOption(args, "--bindings");
        var toolsAssembly = GetOption(args, "--tools-assembly");
        var moduleOpts = ParseKeyValueOptions(args, "--opt");
        bool mockTools = args.Contains("--mock-tools");
        bool autoApprove = args.Contains("--auto-approve");

        var src = await File.ReadAllTextAsync(specPath, ct);
        var spec = AorgParser.ParseFile(specPath);
        var diags = StaticAnalyzer.Analyze(spec);
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            foreach (var d in diags) stderr.WriteLine($"[{d.Severity}] {d.Code}: {d.Message}");
            return 1;
        }
        var intervalRes = DecisionIntervalProver.VerifyAll(spec);
        if (intervalRes.Any(r => !r.Proved))
        {
            foreach (var r in intervalRes.Where(r => !r.Proved))
                stderr.WriteLine($"[SMT] {r.DecisionName}.{r.PropertyName}: FAIL ({r.Counterexample})");
            return 1;
        }

        VerificationReport? proof = null;
        foreach (var v in spec.Verifications)
        {
            var r = OrgModelChecker.Verify(spec, v);
            proof ??= r;
            if (!r.Passed)
            {
                stderr.WriteLine($"Spec failed verification before run: {r.ViolatedProperty}");
                return 1;
            }
        }

        var attest = new ProofAttestation("dev_bfs", true, proof?.ExploredStates ?? 0, proof?.TransitionsExplored ?? 0, [], "aorg/1.0.0");
        var bundle = OrgBundle.Build(spec, src, attest);
        var foundryConfig = BuildRuntimeConfig(spec, bindingsPath);

        var (module, toolAdapters, externs, moduleApproval, modulePresets) = LoadToolModule(spec, toolsAssembly, moduleOpts, mockTools);
        IHumanApprovalHandler approvals = moduleApproval ?? (autoApprove ? new AutoApproveHandler() : new AutoRejectHandler());

        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundryConfig, toolAdapters, approvals, externs);
        var scenarios = modulePresets.Count > 0 ? modulePresets : WorldScenarioDeriver.DeriveFromSpec(spec);

        stdout.WriteLine($"Running `{spec.Name}` v{spec.Version} ({scenarios.Count} scenario(s), mockTools={mockTools}, plugin={(module?.GetType().Name ?? "none")})");
        foreach (var sc in scenarios)
        {
            ct.ThrowIfCancellationRequested();
            var corrId = sc.Id;
            var payload = new Dictionary<string, object?>(sc.Payload, StringComparer.Ordinal);
            if (module is not null)
                payload = await module.PrepareInboundPayloadAsync(sc.MsgType, payload, moduleOpts, ct);
            var mdecl = spec.Messages.FirstOrDefault(m => m.Name == sc.MsgType);
            var idField = mdecl?.Fields.FirstOrDefault(f => f.TypeName == "Id")?.Name;
            if (idField is not null && (module is null || !payload.ContainsKey(idField) || string.IsNullOrWhiteSpace(payload[idField]?.ToString())))
                payload[idField] = corrId;

            stdout.WriteLine($"\n--- [{corrId}] {sc.Description} ---");
            await engine.SubmitExternalAsync(corrId, sc.ExternalSender, sc.TargetActor, sc.MsgType, payload, ct: ct);
            foreach (var ev in engine.FlightLog.Where(f => f.CorrelationId == corrId))
                stdout.WriteLine($"  • {ev.EventKind,-24} | {ev.Principal,-30} | {ev.Detail}");
        }

        return 0;
    }

    private static async Task<int> CmdVizAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length < 1) { stderr.WriteLine("Usage: aorg viz <spec.aorg> [--port 5179] [--bindings <aorg.dev.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools]"); return 1; }
        var specPath = args[0];
        int port = int.TryParse(GetOption(args, "--port"), out var p) ? p : 5179;
        var bindingsPath = GetOption(args, "--bindings");
        var toolsAssembly = GetOption(args, "--tools-assembly");
        var moduleOpts = ParseKeyValueOptions(args, "--opt");
        bool mockTools = args.Contains("--mock-tools");

        var src = await File.ReadAllTextAsync(specPath, ct);
        var spec = AorgParser.ParseFile(specPath);
        var diags = StaticAnalyzer.Analyze(spec);
        if (diags.Any(d => d.Severity == "ERROR"))
        {
            foreach (var d in diags) stderr.WriteLine($"[{d.Severity}] {d.Code}: {d.Message}");
            return 1;
        }
        var intervalRes = DecisionIntervalProver.VerifyAll(spec);
        if (intervalRes.Any(r => !r.Proved))
        {
            foreach (var r in intervalRes.Where(r => !r.Proved))
                stderr.WriteLine($"[SMT] {r.DecisionName}.{r.PropertyName}: FAIL ({r.Counterexample})");
            return 1;
        }
        VerificationReport? proof = null;
        foreach (var v in spec.Verifications)
        {
            var r = OrgModelChecker.Verify(spec, v);
            proof ??= r;
            if (!r.Passed) { proof = r; break; }
        }
        var attest = new ProofAttestation("dev_bfs", proof?.Passed ?? true, proof?.ExploredStates ?? 0, proof?.TransitionsExplored ?? 0, [], "aorg/1.0.0");
        var bundle = OrgBundle.Build(spec, src, attest);
        var foundryConfig = BuildRuntimeConfig(spec, bindingsPath);

        var (module, toolAdapters, externs, moduleApproval, modulePresets) = LoadToolModule(spec, toolsAssembly, moduleOpts, mockTools);

        var broker = new InteractiveApprovalBroker(moduleApproval ?? new AutoApproveHandler(), interactiveByDefault: true);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundryConfig, toolAdapters, broker, externs);
        var tla = spec.Verifications.Count > 0 ? TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]) : "";
        var scenarios = module is not null ? modulePresets : WorldScenarioDeriver.DeriveFromSpec(spec);

        Func<string, Dictionary<string, object?>, CancellationToken, Task<Dictionary<string, object?>>>? prepare =
            module is null ? null : (msgType, payload, token) => module.PrepareInboundPayloadAsync(msgType, payload, moduleOpts, token);

        var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, src, tla, proof, null, engine, foundryConfig, broker, scenarios, port, prepare));

        using var reg = ct.Register(() => app.Lifetime.StopApplication());
        stdout.WriteLine($"auto-org visualizer for `{spec.Name}` listening on http://127.0.0.1:{port} (plugin={(module?.GetType().Name ?? "none")}, mockTools={mockTools}, presets={scenarios.Count})");
        stdout.WriteLine("Press Ctrl+C to stop.");
        await app.RunAsync();
        return 0;
    }

    private static (
        IOrgToolModule? Module,
        IOrgToolAdapter[] Tools,
        IOrgExternDispatcher? Externs,
        IHumanApprovalHandler? Approval,
        IReadOnlyList<VisualizerScenario> Presets)
        LoadToolModule(OrgSpec spec, string? assemblyPath, Dictionary<string, string> opts, bool mockFallback)
    {
        IOrgToolModule? module = null;
        var toolsByName = new Dictionary<string, IOrgToolAdapter>(StringComparer.Ordinal);
        IOrgExternDispatcher? externs = null;
        IHumanApprovalHandler? approval = null;
        var presets = new List<VisualizerScenario>();

        if (!string.IsNullOrWhiteSpace(assemblyPath))
        {
            var fullPath = Path.GetFullPath(assemblyPath);
            var asm = System.Reflection.Assembly.LoadFrom(fullPath);
            var modType = asm.GetTypes().FirstOrDefault(t => !t.IsAbstract && !t.IsInterface && typeof(IOrgToolModule).IsAssignableFrom(t))
                ?? throw new InvalidOperationException($"No public IOrgToolModule implementation found in '{fullPath}'.");
            module = (IOrgToolModule)Activator.CreateInstance(modType)!;
            foreach (var t in module.CreateTools(opts))
                toolsByName[t.ToolName] = t;
            externs = module.CreateExterns(opts);
            approval = module.CreateApprovalHandler(opts);
            foreach (var pr in module.GetPresets(opts))
                presets.Add(new VisualizerScenario(pr.Id, pr.Title, pr.Description, pr.ExternalSender, pr.TargetActor, pr.MsgType, pr.Payload));
        }

        if (mockFallback)
        {
            foreach (var td in spec.Tools)
                toolsByName.TryAdd(td.Name, new RecordingMockToolAdapter(td));
            externs ??= spec.ExternFunctions.Count > 0 ? new ContractSatisfyingMockExternDispatcher(spec) : null;
        }

        return (module, toolsByName.Values.ToArray(), externs, approval, presets);
    }

    private static Dictionary<string, string> ParseKeyValueOptions(string[] args, string flag)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] != flag) continue;
            var kv = args[i + 1];
            var eq = kv.IndexOf('=');
            if (eq > 0) dict[kv[..eq]] = kv[(eq + 1)..];
        }
        return dict;
    }

    private static FoundryRuntimeConfig BuildRuntimeConfig(OrgSpec spec, string? bindingsPath)
    {
        if (bindingsPath is not null)
            return FoundryRuntimeConfig.FromBindingsFile(bindingsPath, spec);

        return new FoundryRuntimeConfig(
            "https://localhost.invalid",
            spec.Agents.Select(a => a.ModelTier).Distinct().ToDictionary(t => t, t => new ModelTierBinding(t)),
            spec.Judges.Select(j => j.DecisionTier).Distinct().ToDictionary(t => t, t => new DecisionTierBinding(t)));
    }

    private static async Task<int> CmdLspAsync(CancellationToken ct)
    {
        var server = new AorgLspServer(Console.OpenStandardInput(), Console.OpenStandardOutput());
        await server.RunAsync(ct).ConfigureAwait(false);
        return 0;
    }

    private static Task<int> CmdCurateAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg curate <spec.aorg> [--bindings <toml>] [--store <MemName>] [--list | --approve <idx|all> | --reject <idx|all>]");
            return Task.FromResult(1);
        }

        var specPath = args[0];
        var bindingsPath = GetOption(args, "--bindings");
        var storeFilter = GetOption(args, "--store");
        var approveArg = GetOption(args, "--approve");
        var rejectArg = GetOption(args, "--reject");

        var spec = AorgParser.ParseFile(specPath);
        var config = BuildRuntimeConfig(spec, bindingsPath);
        var broker = new ScopedMemoryBroker(spec, config.MemoryBindings, config.BaseDirectory);

        var stores = storeFilter is not null
            ? spec.Memories.Where(m => string.Equals(m.Name, storeFilter, StringComparison.Ordinal)).ToList()
            : spec.Memories.ToList();
        if (stores.Count == 0)
        {
            stderr.WriteLine($"Memory store '{storeFilter}' not found in `{spec.Name}`.");
            return Task.FromResult(1);
        }

        if (approveArg is not null || rejectArg is not null)
        {
            if (storeFilter is null && stores.Count > 1)
            {
                stderr.WriteLine("Specify --store <MemName> when using --approve or --reject on a spec with multiple memories.");
                return Task.FromResult(1);
            }
            var targetStore = stores[0].Name;
            bool isApprove = approveArg is not null;
            var sel = (approveArg ?? rejectArg)!.Trim();
            if (string.Equals(sel, "all", StringComparison.OrdinalIgnoreCase))
            {
                if (isApprove)
                {
                    int n = broker.CurateStagedProposals("CliCurator", targetStore);
                    stdout.WriteLine($"Approved and promoted {n} staged proposal(s) into `{targetStore}`.");
                }
                else
                {
                    int n = broker.PeekStaged(targetStore).Count;
                    broker.ClearStaged(targetStore);
                    stdout.WriteLine($"Rejected and discarded {n} staged proposal(s) from `{targetStore}`.");
                }
                return Task.FromResult(0);
            }
            if (!int.TryParse(sel, out var idx))
            {
                stderr.WriteLine($"Invalid index '{sel}'. Use a 0-based integer index or 'all'.");
                return Task.FromResult(1);
            }
            var countBefore = broker.PeekStaged(targetStore).Count;
            if (idx < 0 || idx >= countBefore)
            {
                stderr.WriteLine($"Index {idx} out of range (staged count: {countBefore}).");
                return Task.FromResult(1);
            }
            broker.CurateStagedAtIndex("CliCurator", targetStore, idx, isApprove);
            stdout.WriteLine(isApprove
                ? $"Approved and promoted proposal [{idx}] into `{targetStore}`."
                : $"Rejected and discarded proposal [{idx}] from `{targetStore}`.");
            return Task.FromResult(0);
        }

        int totalStaged = 0;
        foreach (var mem in stores)
        {
            var staged = broker.PeekStaged(mem.Name);
            var canonical = broker.PeekCanonical(mem.Name);
            stdout.WriteLine($"Memory `{mem.Name}` ({mem.Kind}, {mem.Classification}): {canonical.Count} canonical, {staged.Count} staged");
            for (int i = 0; i < staged.Count; i++)
            {
                var (author, entry) = staged[i];
                totalStaged++;
                stdout.WriteLine($"  [{i}] author={author}");
                stdout.WriteLine($"      + {entry}");
                var closest = FindClosestCanonical(entry, canonical);
                if (closest is not null)
                    stdout.WriteLine($"      ~ closest canonical ({(closest.Value.Score * 100.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture)}% overlap): {closest.Value.Entry}");
            }
        }
        if (totalStaged == 0)
            stdout.WriteLine("No staged quarantine proposals pending.");
        return Task.FromResult(0);
    }

    private static (string Entry, double Score)? FindClosestCanonical(string proposal, IReadOnlyList<string> canonical)
    {
        if (canonical.Count == 0) return null;
        var pTokens = proposal.ToLowerInvariant().Split([' ', '\t', '\r', '\n', ',', '.', ';', ':', '(', ')'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (pTokens.Count == 0) return null;
        string? best = null;
        double bestScore = 0.0;
        foreach (var c in canonical)
        {
            var cTokens = c.ToLowerInvariant().Split([' ', '\t', '\r', '\n', ',', '.', ';', ':', '(', ')'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            if (cTokens.Count == 0) continue;
            int inter = pTokens.Intersect(cTokens).Count();
            double jaccard = (double)inter / pTokens.Union(cTokens).Count();
            if (jaccard > bestScore)
            {
                bestScore = jaccard;
                best = c;
            }
        }
        return best is not null && bestScore >= 0.15 ? (best, bestScore) : null;
    }

    private static Task<int> CmdLearnAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg learn <spec.aorg> --trace <flight.jsonl> --labels <eval.jsonl> [--learn <Name>] [--bindings <toml>] [--out <candidate.toml>] [--apply] [--approved-by <Role>]");
            return Task.FromResult(1);
        }

        var specPath = args[0];
        var tracePath = GetOption(args, "--trace");
        var labelsPath = GetOption(args, "--labels");
        var learnName = GetOption(args, "--learn");
        var bindingsPath = GetOption(args, "--bindings");
        var outPath = GetOption(args, "--out");
        var apply = args.Contains("--apply", StringComparer.Ordinal);
        var approvedBy = GetOption(args, "--approved-by");

        var spec = AorgParser.ParseFile(specPath);
        var diags = StaticAnalyzer.Analyze(spec);
        var errs = diags.Where(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errs.Count > 0)
        {
            foreach (var e in errs) stderr.WriteLine($"error {e.Code}: {e.Message}");
            return Task.FromResult(1);
        }
        var intervalChecks = DecisionIntervalProver.VerifyAll(spec);
        var failedIntervals = intervalChecks.Where(r => !r.Proved).ToList();
        if (failedIntervals.Count > 0)
        {
            foreach (var fi in failedIntervals) stderr.WriteLine($"error INTERVAL_PROOF: {fi.DecisionName}.{fi.PropertyName}: {fi.Counterexample}");
            return Task.FromResult(1);
        }

        var learnDecl = learnName is not null
            ? spec.LearnLoops.FirstOrDefault(l => string.Equals(l.Name, learnName, StringComparison.Ordinal))
            : spec.LearnLoops.FirstOrDefault();
        if (learnName is not null && learnDecl is null)
        {
            stderr.WriteLine($"Learn block '{learnName}' not found in `{spec.Name}`.");
            return Task.FromResult(1);
        }

        if (string.IsNullOrWhiteSpace(tracePath))
        {
            stderr.WriteLine("Missing required --trace <flight.jsonl>.");
            return Task.FromResult(1);
        }
        var effectiveLabels = labelsPath ?? learnDecl?.FrozenEvaluatorPath;
        if (string.IsNullOrWhiteSpace(effectiveLabels))
        {
            stderr.WriteLine("Missing required --labels <eval.jsonl> (or declare `evaluator: frozen(\"...\")` in a `learn` block).");
            return Task.FromResult(1);
        }
        if (!Path.IsPathRooted(effectiveLabels) && !File.Exists(effectiveLabels))
        {
            var relToSpec = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(specPath))!, effectiveLabels));
            if (File.Exists(relToSpec)) effectiveLabels = relToSpec;
        }

        IReadOnlyDictionary<string, double>? baselineOverrides = null;
        if (bindingsPath is not null)
        {
            var cfg = OrgBindingsLoader.LoadFile(bindingsPath);
            OrgBindingsLoader.ValidateAgainstSpec(cfg, spec);
            baselineOverrides = cfg.Tunables;
        }

        var traces = LearnLoopEngine.LoadTraces(tracePath);
        var labels = LearnLoopEngine.LoadFrozenLabels(effectiveLabels);
        var report = LearnLoopEngine.Optimize(spec, traces, labels, baselineOverrides, learnDecl);

        // Validate candidate tunables strictly against `.aorg` proven intervals
        var candidateToml = LearnLoopEngine.RenderTunablesToml(report.CandidateTunables);
        var parsedCandidate = OrgBindingsLoader.Parse(candidateToml);
        OrgBindingsLoader.ValidateAgainstSpec(parsedCandidate, spec);

        stdout.WriteLine($"Learn `{report.LearnName}` on `{spec.Name}` ({traces.Count} trace turn(s), {report.TotalLabeled} frozen label(s))");
        stdout.WriteLine($"  Baseline score : {(report.BaselineScore * 100.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}% ({report.BaselineMatches}/{report.TotalLabeled})");
        stdout.WriteLine($"  Candidate score: {(report.CandidateScore * 100.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}% ({report.CandidateMatches}/{report.TotalLabeled})");
        stdout.WriteLine($"  Zero violations: {report.ZeroContractViolations}");
        stdout.WriteLine("  Tunables:");
        foreach (var (k, v) in report.CandidateTunables.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var bv = report.BaselineTunables.GetValueOrDefault(k);
            var delta = Math.Abs(v - bv) > 1e-9 ? $" (was {bv.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)})" : " (unchanged)";
            stdout.WriteLine($"    {k} = {v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}{delta}");
        }
        if (report.Diffs.Count > 0)
        {
            stdout.WriteLine($"  Counterfactual diffs ({report.Diffs.Count}):");
            foreach (var d in report.Diffs)
                stdout.WriteLine($"    [{d.CorrelationId}] expected={d.Expected} baseline={d.BaselineActual} -> candidate={d.CandidateActual}");
        }

        if (!report.ZeroContractViolations)
        {
            stderr.WriteLine("Refusing to write or promote candidate [tunables] because counterfactual replay detected contract violations.");
            return Task.FromResult(1);
        }

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var fullOut = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            WriteFileAtomic(fullOut, candidateToml);
            stdout.WriteLine($"Wrote candidate [tunables] TOML to {outPath}");
        }

        if (apply)
        {
            if (bindingsPath is null)
            {
                stderr.WriteLine("--apply requires --bindings <aorg.toml>.");
                return Task.FromResult(1);
            }
            if (learnDecl?.RequireApprovalRole is not null
                && !string.Equals(approvedBy, learnDecl.RequireApprovalRole, StringComparison.Ordinal))
            {
                stderr.WriteLine($"Promotion requires human approval from role `{learnDecl.RequireApprovalRole}`. Pass --approved-by {learnDecl.RequireApprovalRole} after review.");
                return Task.FromResult(1);
            }
            var orig = File.ReadAllText(bindingsPath);
            var updated = ReplaceTunablesSection(orig, candidateToml);
            WriteFileAtomic(Path.GetFullPath(bindingsPath), updated);
            stdout.WriteLine($"Applied bounded [tunables] promotion to {bindingsPath}");
        }

        return Task.FromResult(0);
    }

    private static string ReplaceTunablesSection(string origToml, string candidateSectionToml)
    {
        var lines = origToml.Replace("\r\n", "\n").Split('\n').ToList();
        int startLine = -1;
        int endLine = lines.Count;
        for (int i = 0; i < lines.Count; i++)
        {
            var stripped = StripTomlComment(lines[i]).Trim();
            if (startLine < 0)
            {
                if (string.Equals(stripped, "[tunables]", StringComparison.Ordinal))
                    startLine = i;
            }
            else if (stripped.StartsWith('[') && stripped.EndsWith(']'))
            {
                endLine = i;
                break;
            }
        }

        var replacementLines = candidateSectionToml.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
        if (startLine >= 0)
        {
            lines.RemoveRange(startLine, endLine - startLine);
            if (startLine < lines.Count) replacementLines.Add("");
            lines.InsertRange(startLine, replacementLines);
        }
        else
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1])) lines.Add("");
            lines.AddRange(replacementLines);
        }
        return string.Join(Environment.NewLine, lines).TrimEnd() + Environment.NewLine;
    }

    private static string StripTomlComment(string line)
    {
        bool inStr = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\')) inStr = !inStr;
            else if (line[i] == '#' && !inStr) return line[..i];
        }
        return line;
    }

    private static void WriteFileAtomic(string fullPath, string content)
    {
        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, fullPath, overwrite: true);
    }

    private static Task<int> CmdShadowReportAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 1)
        {
            stderr.WriteLine("Usage: aorg shadow-report <shadow-diff.jsonl> [--json]");
            return Task.FromResult(1);
        }

        var path = args[0];
        var asJson = args.Contains("--json", StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            stderr.WriteLine($"Shadow divergence log not found: {path}");
            return Task.FromResult(1);
        }

        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var records = new List<ShadowComparisonRecord>();
        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            var rec = JsonSerializer.Deserialize<ShadowComparisonRecord>(trimmed, opts);
            if (rec is not null) records.Add(rec);
        }

        var diverged = records.Where(r => r.Diverged).ToList();
        double rate = records.Count > 0 ? (double)diverged.Count / records.Count : 0.0;

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                totalTurns = records.Count,
                divergedTurns = diverged.Count,
                divergenceRate = Math.Round(rate, 4),
                byActor = diverged.GroupBy(r => r.ActorName).ToDictionary(g => g.Key, g => g.Count()),
                divergences = diverged
            }, new JsonSerializerOptions { WriteIndented = true }));
            return Task.FromResult(0);
        }

        stdout.WriteLine($"Shadow Divergence Report ({path})");
        stdout.WriteLine($"  Sampled turns : {records.Count}");
        stdout.WriteLine($"  Diverged turns: {diverged.Count} ({(rate * 100.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%)");
        if (records.Count > 0)
        {
            stdout.WriteLine($"  Primary law   : {records[0].PrimaryLawSha256[..Math.Min(16, records[0].PrimaryLawSha256.Length)]}...");
            stdout.WriteLine($"  Candidate law : {records[0].CandidateLawSha256[..Math.Min(16, records[0].CandidateLawSha256.Length)]}...");
        }
        foreach (var d in diverged.Take(20))
        {
            stdout.WriteLine($"  [DIVERGED] corr={d.CorrelationId} actor={d.ActorName} msg={d.MsgType}");
            stdout.WriteLine($"    outcome  : {d.PrimaryOutcome} -> {d.ShadowOutcome}");
            if (!d.PrimaryDecisions.SequenceEqual(d.ShadowDecisions))
                stdout.WriteLine($"    decisions: [{string.Join(", ", d.PrimaryDecisions)}] -> [{string.Join(", ", d.ShadowDecisions)}]");
            if (!d.PrimaryOutboxIntents.SequenceEqual(d.ShadowOutboxIntents))
                stdout.WriteLine($"    outbox   : [{string.Join(", ", d.PrimaryOutboxIntents)}] -> [{string.Join(", ", d.ShadowOutboxIntents)}]");
        }
        return Task.FromResult(0);
    }

    private static async Task<int> CmdCertifyAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var builtin = GetOption(args, "--builtin");
        var adapterCmd = GetOption(args, "--adapter");
        var suiteFilter = GetOption(args, "--suite");
        var asJson = args.Contains("--json", StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(builtin) && string.IsNullOrWhiteSpace(adapterCmd))
        {
            stderr.WriteLine("Usage: aorg certify (--builtin dotnet | --adapter \"<command>\") [--suite <1-9|id>] [--json]");
            return 1;
        }

        await using IRuntimeTckAdapter adapter = !string.IsNullOrWhiteSpace(builtin)
            ? builtin.Trim().ToLowerInvariant() switch
            {
                "dotnet" => new DotNetRuntimeTckAdapter(),
                _ => throw new ArgumentException($"Unknown --builtin adapter '{builtin}'. Supported: dotnet.")
            }
            : new StdioRuntimeTckAdapter(adapterCmd!);

        var report = await RuntimeCertificationHarness.RunAsync(adapter, suiteFilter, ct).ConfigureAwait(false);

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }));
            return report.Passed ? 0 : 1;
        }

        stdout.WriteLine($"auto-org Runtime Certification (TCK {report.ProtocolVersion}) — {report.RuntimeName}");
        foreach (var s in report.Suites)
        {
            var tag = s.Passed ? "PASS" : "FAIL";
            stdout.WriteLine($"  [{tag}] Suite {s.Number}: {s.Title} ({s.Checks.Count(c => c.Passed)}/{s.Checks.Count})");
            foreach (var c in s.Checks)
            {
                var ctag = c.Passed ? "ok" : "FAIL";
                stdout.WriteLine($"         [{ctag,-4}] {c.Id} {c.Name}{(c.Passed ? "" : $" -- {c.Detail}")}");
            }
        }
        stdout.WriteLine($"\nResult: {(report.Passed ? "CERTIFIED" : "FAILED")} ({report.PassedChecks}/{report.TotalChecks} checks passed in {report.ElapsedMs}ms)");
        return report.Passed ? 0 : 1;
    }

    private static string? GetOption(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == flag) return args[i + 1];
        return null;
    }

    private static object? UnwrapJson(object? v) => v is JsonElement je
        ? je.ValueKind switch
        {
            JsonValueKind.String => je.GetString(),
            JsonValueKind.Number => je.TryGetInt32(out var iv) ? iv : je.TryGetInt64(out var lv) ? lv : je.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Array => je.EnumerateArray().Select(item => UnwrapJson(item)).ToList(),
            JsonValueKind.Object => je.EnumerateObject().ToDictionary(p => p.Name, p => UnwrapJson(p.Value), StringComparer.Ordinal),
            _ => je.GetRawText()
        }
        : v;
}
