using System.Diagnostics;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;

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
    /// Emits a Snowcat-typed TLA+ module ready for Apalache (and runnable by TLC): per-message-type bag mailboxes,
    /// top-level <c>turn: Int</c> envelope tracking (no <c>_ao_turn</c> payload patching), per-yield-point typed
    /// <c>suspended</c> sets, and <c>\* @type:</c> annotations on every <c>VARIABLE</c>.
    /// </summary>
    public static string EmitTypedTlaModule(OrgSpec spec, VerifyDecl verify, ITlaValueDomains? domains = null) =>
        TlaEmitter.EmitTlaModule(spec, verify, domains, snowcatTyped: true);

    /// <summary>
    /// VARIABLEs of the emitted module that carry no preceding Snowcat <c>\* @type: ...;</c> annotation
    /// (Apalache rejects a module with any untyped variable).
    /// </summary>
    public static IReadOnlyList<string> UntypedVariables(string tlaModule)
    {
        var lines = tlaModule.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var untyped = new List<string>();
        for (int i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("VARIABLES ", StringComparison.Ordinal))
            {
                untyped.AddRange(trimmed["VARIABLES ".Length..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            else if (trimmed.StartsWith("VARIABLE ", StringComparison.Ordinal))
            {
                var v = trimmed["VARIABLE ".Length..].Trim();
                var prev = i > 0 ? lines[i - 1].Trim() : "";
                bool hasType = prev.StartsWith(@"\* @type:", StringComparison.Ordinal) && prev.EndsWith(';');
                if (!hasType) untyped.Add(v);
            }
        }
        return untyped;
    }

    /// <summary>
    /// Emits the Snowcat-typed TLA+ module and invokes `apalache-mc check` when installed on PATH.
    /// Apalache performs bounded symbolic model checking (default `--length`), so results are always recorded with
    /// <see cref="SymbolicBackendResult.Exhaustive"/> = <c>false</c>.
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
                EmittedPath: null, UsedExternalSolver: false, Exhaustive: false);
        }
        File.WriteAllText(tlaPath, typed);
        File.WriteAllText(cfgPath, TlaEmitter.EmitTlcConfig(spec, verify, snowcatTyped: true));

        var untyped = UntypedVariables(typed);
        if (untyped.Count > 0)
        {
            sw.Stop();
            return new SymbolicBackendResult(
                "apalache",
                Passed: false,
                Available: false,
                Summary: $"Emitted module has untyped Snowcat variables: {string.Join(", ", untyped)}. Use `--backend tlc` or report a bug. Emitted to {tlaPath}.",
                ElapsedMs: sw.ElapsedMilliseconds,
                EmittedPath: tlaPath,
                UsedExternalSolver: false,
                Exhaustive: false);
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
                UsedExternalSolver: false,
                Exhaustive: false);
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
                UsedExternalSolver: true,
                Exhaustive: false);
        }
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        sw.Stop();

        bool ok = proc.ExitCode == 0 && stdout.Contains("The outcome is: NoError", StringComparison.OrdinalIgnoreCase);
        return new SymbolicBackendResult(
            "apalache",
            Passed: ok,
            Available: true,
            Summary: ok ? $"Apalache bounded symbolic check passed ({Path.GetFileName(tlaPath)})" : $"Apalache failed (exit={proc.ExitCode}): {(stderr.Length > 0 ? stderr : stdout)}",
            ElapsedMs: sw.ElapsedMilliseconds,
            EmittedPath: tlaPath,
            UsedExternalSolver: true,
            Exhaustive: false);
    }

    /// <summary>
    /// Symbolic interval + compositional check (`--backend z3`):
    /// runs `DecisionIntervalProver` + `CompositionalVerifier` and also invokes Z3 via SMT-LIB
    /// when available; sets `UsedExternalSolver` honestly so `strict_formal` is ONLY minted when a real SMT solver runs.
    /// </summary>
    public static SymbolicBackendResult RunZ3Symbolic(OrgSpec spec, VerifyDecl verify)
    {
        if (verify.ConservationClaims.Count > 0)
            return new("z3", false, false, ProofReferenceBinder.Analyze(spec, verify).FirstOrDefault()?.ToString()
                ?? ConservationDecl.RequiresInduction, 0);
        if (verify.KeyRelationClaims.Count > 0)
            return new("z3", false, false, KeyRelationDecl.RequiresInduction, 0);
        if (verify.EffectList.Count > 0 || spec.Verifications.Any(v => v.EffectList.Count > 0))
            return new SymbolicBackendResult("z3", Passed: false, Available: false,
                Summary: "The decision-only Z3 backend cannot prove committed effect contracts. Use BFS or aorg prove.",
                ElapsedMs: 0, UsedExternalSolver: false);
        var sw = Stopwatch.StartNew();
        var decProofs = DecisionIntervalProver.VerifyAll(spec);
        var failedDec = decProofs.FirstOrDefault(p => p.Failed);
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
        // Domain projections over-approximate the org; an inconclusive composition is decided by the whole-org check.
        var whole = comp.Inconclusive ? OrgModelChecker.Verify(spec, verify) : null;
        if (!comp.Passed && whole is not { Passed: true })
        {
            sw.Stop();
            return new SymbolicBackendResult(
                "z3",
                Passed: false,
                Available: true,
                Summary: $"Failed: {(whole is null ? comp.FailureSummary : whole.ViolatedProperty ?? whole.FailureKind ?? "invariant violation")}",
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
                UsedExternalSolver: usedRealZ3,
                DecisionsChecked: z3Checked,
                DecisionsSkipped: z3Skipped);
        }

        int proved = decProofs.Count(p => p.Proved);
        var summary = $"Interval proofs ({proved} proved, {decProofs.Count - proved} skipped) + compositional check ({comp.TotalExploredStates} states across {comp.Domains.Count} domain(s){(whole is null ? "" : $"; inconclusive, decided by whole-org BFS over {whole.ExploredStates} states")})";
        return new SymbolicBackendResult(
            "z3",
            Passed: true,
            Available: true,
            Summary: usedRealZ3 ? $"External Z3 SMT ({z3Note}) + {summary}"
                : z3Skipped > 0 ? $"{summary}; external Z3 skipped {z3Skipped} unsupported decision(s)"
                : $"{summary} (built-in prover; {z3Note})",
            ElapsedMs: sw.ElapsedMilliseconds,
            UsedExternalSolver: usedRealZ3,
            DecisionsChecked: z3Checked,
            DecisionsSkipped: z3Skipped);
    }

    private static bool TryVerifyWithExternalZ3(OrgSpec spec, out string note, out bool failed, out int checkedCount, out int skippedCount)
    {
        note = "no first/unique decisions";
        failed = false;
        checkedCount = skippedCount = 0;
        var decisions = spec.Decisions.Where(d => d.HitPolicy is "first" or "unique").ToList();
        if (decisions.Count == 0) return false;

        var info = SmtSolverLocator.Locate(out note, z3Only: true);
        if (info == null || info.Kind == "cvc5")
        {
            if (info != null) note = "Z3 required for this backend";
            using var bundle = BundledZ3.Open();
            failed = bundle != null || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar));
            return false;
        }

        SmtSession? session = null;
        try
        {
            using var solver = session = SmtSession.Start(info);
            foreach (var decision in decisions)
            {
                if (new DecisionSmt().TryCheck(solver, decision, spec.Enums)) checkedCount++;
                else skippedCount++;
            }
            note = $"{checkedCount} decision(s) proved" +
                (skippedCount > 0 ? $", {skippedCount} skipped (unsupported SMT encoding)" : "") +
                $" via {info.Description}";
            return checkedCount > 0;
        }
        catch (Exception e) when (e is SmtSolverException or IOException or System.ComponentModel.Win32Exception)
        {
            failed = true;
            note = e.Message;
            return session?.QueryCount > 0;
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
