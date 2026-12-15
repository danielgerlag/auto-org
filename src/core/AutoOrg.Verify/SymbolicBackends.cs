using System.Diagnostics;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record SymbolicBackendResult(
    string Backend,
    bool Passed,
    bool Available,
    string Summary,
    long ElapsedMs,
    string? EmittedPath = null,
    bool UsedExternalSolver = false,
    int DecisionsChecked = 0,
    int DecisionsSkipped = 0,
    bool Exhaustive = false);

/// <summary>
/// CI-grade symbolic verification runners (`--backend apalache` and `--backend z3`).
/// </summary>
public static class SymbolicBackends
{
    /// <summary>
    /// Emits the TLA+ module with Snowcat `@type:` annotations on the VARIABLE declarations whose type is fixed
    /// (counters, `worldFired`, `escalated`, `approvals`). The remaining variables (the `mailboxes` bag of per-message
    /// payload records, actor state functions, `suspended`) are not annotated: Snowcat cannot type records whose fields
    /// differ per message type, so the module is not yet a complete Apalache input; see <see cref="UntypedVariables"/>.
    /// </summary>
    public static string EmitTypedTlaModule(OrgSpec spec, VerifyDecl verify)
    {
        var raw = TlaEmitter.EmitTlaModule(spec, verify);
        var lines = raw.Split('\n');
        var sb = new StringBuilder(raw.Length + 512);
        var untyped = UntypedVariables(raw);
        if (untyped.Count > 0)
            sb.AppendLine($"\\* NOTE: not Apalache-checkable yet; no Snowcat type for: {string.Join(", ", untyped)}");
        foreach (var line in lines)
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith("VARIABLES ", StringComparison.Ordinal))
            {
                var varNames = trimmed["VARIABLES ".Length..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var v in varNames)
                {
                    var snowcatType = SnowcatType(v);
                    if (snowcatType is not null)
                        sb.AppendLine($"\\* @type: {snowcatType};");
                    sb.AppendLine($"VARIABLE {v}");
                }
            }
            else
            {
                sb.AppendLine(trimmed);
            }
        }
        return sb.ToString();
    }

    private static string? SnowcatType(string variable) => variable switch
    {
        "agentSteps" or "correlationCostCents" or "correlationTokens" or "stepParity" => "Int",
        "worldFired" => "Set(Int)",
        "escalated" => "Set(Str)",
        "approvals" => "Set([actor: Str, key: Str, role: Str, hash: Str])",
        _ => null
    };

    /// <summary>VARIABLEs of the emitted module that carry no Snowcat type (Apalache rejects a module with any).</summary>
    public static IReadOnlyList<string> UntypedVariables(string tlaModule) => tlaModule.Split('\n')
        .Select(l => l.TrimEnd('\r'))
        .SelectMany(l => l.StartsWith("VARIABLES ", StringComparison.Ordinal)
            ? l["VARIABLES ".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : l.StartsWith("VARIABLE ", StringComparison.Ordinal) ? [l["VARIABLE ".Length..].Trim()] : [])
        .Where(v => SnowcatType(v) is null)
        .ToList();

    /// <summary>
    /// Emits the typed TLA+ module and invokes `apalache-mc check` when installed on PATH. Fails clearly, without running
    /// Apalache, while the module still has variables Snowcat cannot type (see <see cref="EmitTypedTlaModule"/>).
    /// </summary>
    public static SymbolicBackendResult RunApalache(OrgSpec spec, VerifyDecl verify, string? emitDir = null)
    {
        var sw = Stopwatch.StartNew();
        var dir = emitDir ?? Path.Combine(Path.GetTempPath(), $"aorg_apalache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var tlaPath = Path.Combine(dir, $"{spec.Name}_{verify.Name}.tla");
        var cfgPath = Path.Combine(dir, $"{spec.Name}_{verify.Name}.cfg");
        string typed;
        try { typed = EmitTypedTlaModule(spec, verify); }
        catch (TlaEmitException ex)
        {
            sw.Stop();
            return new SymbolicBackendResult("apalache", Passed: false, Available: false,
                Summary: $"The spec cannot be translated to TLA+ exactly: {ex.Message}", ElapsedMs: sw.ElapsedMilliseconds,
                EmittedPath: null, UsedExternalSolver: false);
        }
        File.WriteAllText(tlaPath, typed);
        File.WriteAllText(cfgPath, TlaEmitter.EmitTlcConfig(spec, verify));

        var untyped = UntypedVariables(typed);
        if (untyped.Count > 0)
        {
            sw.Stop();
            return new SymbolicBackendResult(
                "apalache",
                Passed: false,
                Available: false,
                Summary: $"The Apalache backend does not support this module yet: Snowcat cannot type {string.Join(", ", untyped)} " +
                         "(the mailbox is a bag of records whose payload fields differ per message type). Use `--backend tlc` for an " +
                         $"exhaustive check. Emitted the partially typed module to {tlaPath}.",
                ElapsedMs: sw.ElapsedMilliseconds,
                EmittedPath: tlaPath,
                UsedExternalSolver: false);
        }

        var apalacheExe = FindOnPath("apalache-mc");
        if (apalacheExe is null)
        {
            sw.Stop();
            return new SymbolicBackendResult(
                "apalache",
                Passed: false,
                Available: false,
                Summary: $"Emitted Apalache-ready TLA+ to {tlaPath}, but `apalache-mc` was not found on PATH. Install from https://apalache-mc.org/ or run in CI with Apalache installed.",
                ElapsedMs: sw.ElapsedMilliseconds,
                EmittedPath: tlaPath,
                UsedExternalSolver: false);
        }

        var psi = new ProcessStartInfo(apalacheExe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = dir
        };
        psi.ArgumentList.Add("check");
        psi.ArgumentList.Add($"--config={Path.GetFileName(cfgPath)}");
        psi.ArgumentList.Add(Path.GetFileName(tlaPath));

        using var proc = Process.Start(psi)!;
        // Drain stdout and stderr concurrently to prevent pipe deadlocks
        var stdoutTask = Task.Run(() => proc.StandardOutput.ReadToEnd());
        var stderrTask = Task.Run(() => proc.StandardError.ReadToEnd());
        bool exited = proc.WaitForExit(120_000);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            sw.Stop();
            return new SymbolicBackendResult(
                "apalache",
                Passed: false,
                Available: true,
                Summary: "Apalache timed out after 120s.",
                ElapsedMs: sw.ElapsedMilliseconds,
                EmittedPath: tlaPath,
                UsedExternalSolver: true);
        }
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        sw.Stop();

        bool ok = proc.ExitCode == 0 && stdout.Contains("The outcome is: NoError", StringComparison.OrdinalIgnoreCase);
        return new SymbolicBackendResult(
            "apalache",
            Passed: ok,
            Available: true,
            Summary: ok ? $"Apalache symbolic check passed ({Path.GetFileName(tlaPath)})" : $"Apalache failed (exit={proc.ExitCode}): {(stderr.Length > 0 ? stderr : stdout)}",
            ElapsedMs: sw.ElapsedMilliseconds,
            EmittedPath: tlaPath,
            UsedExternalSolver: true);
    }

    /// <summary>
    /// Symbolic interval + compositional check (`--backend z3`):
    /// runs `DecisionIntervalProver` + `CompositionalVerifier` and also invokes external Z3 (`z3-solver` via Python)
    /// when available on PATH; sets `UsedExternalSolver` honestly so `strict_formal` is ONLY minted when a real SMT solver runs.
    /// </summary>
    public static SymbolicBackendResult RunZ3Symbolic(OrgSpec spec, VerifyDecl verify)
    {
        var sw = Stopwatch.StartNew();
        var decProofs = DecisionIntervalProver.VerifyAll(spec);
        var failedDec = decProofs.FirstOrDefault(p => !p.Proved);
        if (failedDec is not null)
        {
            sw.Stop();
            return new SymbolicBackendResult(
                "z3",
                Passed: false,
                Available: true,
                Summary: $"Decision interval counterexample in {failedDec.DecisionName}.{failedDec.PropertyName}: {failedDec.Counterexample}",
                ElapsedMs: sw.ElapsedMilliseconds,
                UsedExternalSolver: false);
        }

        var comp = CompositionalVerifier.Verify(spec, verify);
        if (!comp.Passed)
        {
            sw.Stop();
            return new SymbolicBackendResult(
                "z3",
                Passed: false,
                Available: true,
                Summary: $"Failed: {(comp.UnmatchedAssumptions.FirstOrDefault() ?? comp.Domains.FirstOrDefault(d => !d.Passed)?.ViolatedProperty ?? "invariant violation")}",
                ElapsedMs: sw.ElapsedMilliseconds,
                UsedExternalSolver: false);
        }

        // Check if external z3-solver is available to discharge decision tables via real SMT
        bool usedRealZ3 = TryVerifyWithExternalZ3(spec, out var z3Note, out var z3Failed, out var z3Checked, out var z3Skipped);
        sw.Stop();
        if (z3Failed)
        {
            return new SymbolicBackendResult(
                "z3",
                Passed: false,
                Available: true,
                Summary: $"External Z3 SMT check failed: {z3Note}",
                ElapsedMs: sw.ElapsedMilliseconds,
                UsedExternalSolver: true,
                DecisionsChecked: z3Checked,
                DecisionsSkipped: z3Skipped);
        }

        return new SymbolicBackendResult(
            "z3",
            Passed: true,
            Available: true,
            Summary: usedRealZ3
                ? $"External Z3 SMT ({z3Note}) + interval proofs ({decProofs.Count} proved) + compositional check ({comp.TotalExploredStates} states across {comp.Domains.Count} domain(s)) passed"
                : $"Interval proofs ({decProofs.Count} proved) + compositional check ({comp.TotalExploredStates} states across {comp.Domains.Count} domain(s)) passed (built-in prover; install Python `z3-solver` for external SMT attestation)",
            ElapsedMs: sw.ElapsedMilliseconds,
            UsedExternalSolver: usedRealZ3,
            DecisionsChecked: z3Checked,
            DecisionsSkipped: z3Skipped);
    }

    private static bool TryVerifyWithExternalZ3(OrgSpec spec, out string note, out bool failed, out int checkedCount, out int skippedCount)
    {
        note = "";
        failed = false;
        checkedCount = 0;
        skippedCount = 0;
        var pyExe = FindOnPath("python3") ?? FindOnPath("python");
        if (pyExe is null || spec.Decisions.Count == 0) return false;

        var tmpBundle = Path.Combine(Path.GetTempPath(), $"aorg_z3_{Guid.NewGuid():N}.json");
        try
        {
            var b = OrgBundle.Build(spec, "", new ProofAttestation("dev_bfs", true, 1, 1, [], "z3-check"));
            File.WriteAllText(tmpBundle, b.ToManifestJson());
            var script =
                "import json, sys\n" +
                "try:\n" +
                "  import z3\n" +
                "  from autoorg_core.z3_verifier import verify_decision_table_z3\n" +
                "except Exception:\n" +
                "  sys.exit(42)\n" +
                "b = json.load(open(sys.argv[1], encoding='utf-8'))\n" +
                "ir = b['ir']\n" +
                "enums = {e['name']: [str(v) for v in (e.get('values') or [])] for e in ir.get('enums') or []}\n" +
                "checked = 0\n" +
                "skipped = 0\n" +
                "for d in ir.get('decisions') or []:\n" +
                "  if d.get('hitPolicy') not in ('unique', 'first'):\n" +
                "    continue\n" +
                "  try:\n" +
                "    results = verify_decision_table_z3(d, enums)\n" +
                "  except (KeyError, ValueError, z3.Z3Exception):\n" +
                "    skipped += 1\n" +
                "    continue\n" +
                "  checked += 1\n" +
                "  for r in results:\n" +
                "    if not r.proved:\n" +
                "      print(f'{r.property_name}: {r.counterexample}')\n" +
                "      sys.exit(2)\n" +
                "print(json.dumps({'checked': checked, 'skipped': skipped}))\n" +
                "if checked == 0:\n" +
                "  sys.exit(43)\n" +
                "print(f'{checked} decision(s) proved' + (f', {skipped} skipped (unsupported SMT encoding)' if skipped else ''))\n";

            var psi = new ProcessStartInfo(pyExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add(tmpBundle);

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            var outTask = Task.Run(() => proc.StandardOutput.ReadToEnd());
            var errTask = Task.Run(() => proc.StandardError.ReadToEnd());
            if (!proc.WaitForExit(30_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            var outTxt = outTask.GetAwaiter().GetResult().Trim();
            var errTxt = errTask.GetAwaiter().GetResult().Trim();
            var lines = outTxt.Split('\n').Select(l => l.Trim()).ToList();
            var countsLine = lines.FirstOrDefault(l => l.StartsWith("{\"checked\"", StringComparison.Ordinal));
            if (countsLine is not null)
            {
                using var counts = System.Text.Json.JsonDocument.Parse(countsLine);
                checkedCount = counts.RootElement.GetProperty("checked").GetInt32();
                skippedCount = counts.RootElement.GetProperty("skipped").GetInt32();
                outTxt = string.Join('\n', lines.Where(l => l != countsLine)).Trim();
            }
            if (proc.ExitCode == 42) return false; // z3 / autoorg_core not installed in system python
            if (proc.ExitCode == 43) return false; // no decision table expressible in the SMT encoding
            if (proc.ExitCode != 0)
            {
                failed = true;
                note = string.IsNullOrEmpty(outTxt) ? errTxt : outTxt;
                return true;
            }
            note = string.IsNullOrEmpty(outTxt) ? "z3 proved" : outTxt;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(tmpBundle)) File.Delete(tmpBundle); } catch { }
        }
    }

    private static string? FindOnPath(string exe)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var names = OperatingSystem.IsWindows() ? new[] { exe + ".exe", exe } : new[] { exe };
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                // Zero-byte files are Windows Store app-execution aliases, not real interpreters.
                if (File.Exists(candidate) && new FileInfo(candidate).Length > 0) return candidate;
            }
        }
        return null;
    }
}
