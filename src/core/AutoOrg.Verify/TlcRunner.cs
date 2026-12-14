using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record TlcRunResult(
    string VerifyName,
    bool Passed,
    int StatesGenerated,
    int DistinctStates,
    long ElapsedMs,
    string? ViolatedProperty,
    string RawOutput)
{
    /// <summary>TLC error trace mapped back to `.aorg` steps (null when TLC passed or printed no trace).</summary>
    public TlcCounterexample? Counterexample { get; init; }
}

/// <summary>
/// Executes the real external TLA+ TLC model checker (`tlc2.TLC` from `tla2tools.jar`)
/// on modules emitted by `TlaEmitter` or standalone `.tla` protocol specifications.
/// Auto-discovers Java via `JAVA_HOME`, `mise which java`, or `PATH`, and `tla2tools.jar`
/// via `TLA2TOOLS_JAR` or `~/.aorg/tools/tla2tools.jar`.
/// </summary>
public static partial class TlcRunner
{
    [GeneratedRegex(@"(\d+)\s+states generated,\s+(\d+)\s+distinct states found")]
    private static partial Regex StatesRegex();

    [GeneratedRegex(@"Error:\s+(Invariant|Temporal properties|Action property|Deadlock)[^\r\n]*")]
    private static partial Regex ErrorRegex();

    public static string? FindJavaBinary()
    {
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            var bin = Path.Combine(javaHome, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
            if (File.Exists(bin)) return bin;
        }

        // Prefer mise-managed JDK when mise.toml is present!
        var miseJava = TryRunCapture("mise", ["which", "java"]);
        if (!string.IsNullOrWhiteSpace(miseJava) && File.Exists(miseJava))
            return miseJava;

        var miseLocal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "mise", "installs", "java");
        if (Directory.Exists(miseLocal))
        {
            var found = Directory.GetFiles(miseLocal, OperatingSystem.IsWindows() ? "java.exe" : "java", SearchOption.AllDirectories)
                .FirstOrDefault(p => p.EndsWith(Path.Combine("bin", OperatingSystem.IsWindows() ? "java.exe" : "java"), StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }

        var pathJava = TryRunCapture(OperatingSystem.IsWindows() ? "where" : "which", ["java"]);
        if (!string.IsNullOrWhiteSpace(pathJava) && File.Exists(pathJava))
        {
            // On macOS, /usr/bin/java is a stub that fails when no system JDK is installed
            var verCheck = TryRunCapture(pathJava, ["-version"]);
            if (!string.IsNullOrWhiteSpace(verCheck) && !verCheck.Contains("Unable to locate a Java Runtime", StringComparison.OrdinalIgnoreCase))
                return pathJava;
        }

        return null;
    }

    public static string? FindTla2ToolsJar()
    {
        var envJar = Environment.GetEnvironmentVariable("TLA2TOOLS_JAR");
        if (!string.IsNullOrWhiteSpace(envJar) && File.Exists(envJar))
            return envJar;

        var homeJar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aorg", "tools", "tla2tools.jar");
        if (File.Exists(homeJar)) return homeJar;

        var localJar = Path.Combine(Directory.GetCurrentDirectory(), ".aorg", "tools", "tla2tools.jar");
        if (File.Exists(localJar)) return localJar;

        return null;
    }

    public static bool IsAvailable() => FindJavaBinary() is not null && FindTla2ToolsJar() is not null;

    /// <param name="workers">TLC worker threads (default `auto`). Only a single worker guarantees a shortest counterexample.</param>
    public static TlcRunResult VerifyFile(string tlaPath, string cfgPath, string verifyName, int timeoutSeconds = 120, int? workers = null)
    {
        var java = FindJavaBinary()
            ?? throw new InvalidOperationException("Java runtime not found. Install Temurin 21 via `mise install` (mise.toml) or set JAVA_HOME.");
        var jar = FindTla2ToolsJar()
            ?? throw new InvalidOperationException("tla2tools.jar not found. Download to ~/.aorg/tools/tla2tools.jar or set TLA2TOOLS_JAR.");

        var sw = Stopwatch.StartNew();
        var workDir = Path.GetDirectoryName(Path.GetFullPath(tlaPath)) ?? Directory.GetCurrentDirectory();
        var jvmTmpDir = Path.Combine(workDir, $".tlc-tmp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(jvmTmpDir);
        var psi = new ProcessStartInfo(java)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add($"-Djava.io.tmpdir={jvmTmpDir}");
        psi.ArgumentList.Add("-XX:+UseParallelGC");
        psi.ArgumentList.Add("-cp");
        psi.ArgumentList.Add(jar);
        psi.ArgumentList.Add("tlc2.TLC");
        psi.ArgumentList.Add("-workers");
        psi.ArgumentList.Add(workers is int w ? w.ToString(CultureInfo.InvariantCulture) : "auto");
        // Check liveness once the state space is complete, like the BFS checker: a reachable safety violation is
        // always reported before a temporal one (TLC's periodic liveness checks could otherwise report the latter first).
        psi.ArgumentList.Add("-lncheck");
        psi.ArgumentList.Add("final");
        psi.ArgumentList.Add("-cleanup");
        psi.ArgumentList.Add("-deadlock");
        psi.ArgumentList.Add("-config");
        psi.ArgumentList.Add(Path.GetFileName(cfgPath));
        psi.ArgumentList.Add(Path.GetFileName(tlaPath));

        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch TLC JVM process.");
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutSeconds * 1000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"TLC timed out after {timeoutSeconds}s verifying '{verifyName}'.");
            }
            Task.WaitAll(outTask, errTask);
            sw.Stop();

            var combined = outTask.Result + (string.IsNullOrWhiteSpace(errTask.Result) ? "" : "\n" + errTask.Result);
            bool passed = proc.ExitCode == 0 && combined.Contains("Model checking completed. No error has been found.", StringComparison.Ordinal);

            int generated = 0, distinct = 0;
            var sm = StatesRegex().Match(combined);
            if (sm.Success)
            {
                generated = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
                distinct = int.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture);
            }

            string? violated = null;
            if (!passed)
            {
                var em = ErrorRegex().Match(combined);
                violated = em.Success ? em.Value.Trim() : $"TLC exited with code {proc.ExitCode}";
            }

            return new TlcRunResult(verifyName, passed, generated, distinct, sw.ElapsedMilliseconds, violated, combined)
            {
                Counterexample = passed ? null : TlcTraceParser.TryParse(combined)
            };
        }
        finally
        {
            try { Directory.Delete(jvmTmpDir, recursive: true); } catch { }
        }
    }

    public static TlcRunResult VerifyOrgSpec(OrgSpec spec, VerifyDecl verify, string? emitDir = null, int timeoutSeconds = 120, int? workers = null)
    {
        bool temp = string.IsNullOrWhiteSpace(emitDir);
        var dir = temp
            ? Path.Combine(Path.GetTempPath(), $"aorg-tlc-{spec.Name}-{Guid.NewGuid():N}")
            : Path.GetFullPath(emitDir!);
        Directory.CreateDirectory(dir);
        try
        {
            var modName = $"{spec.Name}_{verify.Name}";
            var tlaPath = Path.Combine(dir, $"{modName}.tla");
            var cfgPath = Path.Combine(dir, $"{modName}.cfg");
            File.WriteAllText(tlaPath, TlaEmitter.EmitTlaModule(spec, verify));
            File.WriteAllText(cfgPath, TlaEmitter.EmitTlcConfig(spec, verify));
            var result = VerifyFile(tlaPath, cfgPath, verify.Name, timeoutSeconds, workers);
            return result.Passed ? result : result with { Counterexample = TlcTraceParser.TryParse(result.RawOutput, spec, verify) };
        }
        finally
        {
            if (temp)
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    private static string? TryRunCapture(string file, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            var txt = !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : stderr.Trim();
            return p.ExitCode == 0 ? txt.Split('\n')[0].Trim() : null;
        }
        catch { return null; }
    }
}
