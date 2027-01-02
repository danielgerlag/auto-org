using AutoOrg.Verify;
using System.Diagnostics;
using System.Text.Json;

namespace AutoOrg.Cli;

internal static class ProfileCommand
{
    internal const string Usage = "aorg certify --profile portable|durable|interoperable|distributed|integration <target> [--faults] [--report-dir <fresh directory>] [--json]";
    internal sealed record Definition(string Target, string[] Required, string[] Capabilities, string[] Optional);
    internal static readonly Dictionary<string, Definition> Registry = new()
    {
        ["portable"] = new("portable adapter", Enumerable.Range(1,15).SelectMany(RuntimeCertificationHarness.CheckIds).ToArray(),
            CapabilityCommand.Required(Enumerable.Range(1,15)), ["run_model", "run_scenario"]),
        ["durable"] = new("portable adapter", [..RuntimeCertificationHarness.CheckIds(4), ..RuntimeCertificationHarness.CheckIds(13)],
            ["crash_recovery","internal_delivery"], []),
        ["interoperable"] = new("two distinct peers", ["I1","I2","I3","I4","I5","I6"], ["handoff_postgres"], []),
        ["distributed"] = new("orleans", ["D1","D2","D3"], ["owner-loss", "approval", "reminder"], []),
        ["integration"] = new("MAF and LangGraph", ["L1","L2","L3"], ["provider","sandbox"], [])
    };

    internal static CertificationReport Error(string profile, Exception ex)
    {
        var definition = Registry[profile];
        string message = ex.Message.StartsWith("Expected TCK protocolVersion") ? ex.Message : "Adapter unavailable. Check executable and TCK 4.0 hello.";
        var checks = definition.Required.Select(id => new CertificationCheckResult(id, "Preflight", false, message, true)).ToArray();
        return new CertificationReport(definition.Target, RuntimeCertificationHarness.ProtocolVersion, false, 0, checks.Length,
            0, [new(1, profile, profile, false, checks)], false) { Profile = profile, Unavailable = true };
    }

    internal static async Task<CertificationReport> RunAsync(string profile, string[] args, string? builtin,
        string? adapter, string? suite, string? directory, CancellationToken ct)
    {
        if (!Registry.TryGetValue(profile, out var definition)) throw new ArgumentException(Usage);
        bool faults = args.Contains("--faults");
        if (faults && profile != "distributed" || suite != null && profile is not ("portable" or "durable")
            || directory != null && profile is not ("distributed" or "interoperable" or "integration")
            || args.Contains("--store") && profile != "interoperable") throw new ArgumentException(Usage);
        var clock = Stopwatch.StartNew();
        CertificationReport Result(string[] observations, string? problem = null, bool unavailable = false)
        {
            var checks = definition.Required.Select((id,i) => new CertificationCheckResult(id, profile == "distributed" ? definition.Capabilities[i] : id,
                i < observations.Length, i < observations.Length ? observations[i] : problem ?? "Missing evidence",
                NotRun: i >= observations.Length && (unavailable || i > observations.Length))).ToArray();
            bool pass = problem == null && checks.Length > 0 && observations.Length == checks.Length;
            return new CertificationReport(definition.Target, RuntimeCertificationHarness.ProtocolVersion, pass,
                checks.Count(c => c.Passed), checks.Length, clock.ElapsedMilliseconds,
                [new(1, profile, profile, pass, checks)], false) { Profile = profile, Unavailable = unavailable };
        }
        CertificationReport Missing(string reason) => Result([], reason, true);
        if (profile == "integration")
        {
            var root = Environment.GetEnvironmentVariable("AUTOORG_TCK_ROOT");
            if (builtin != "dotnet" || adapter != null || string.IsNullOrWhiteSpace(root) ||
                !Path.IsPathFullyQualified(root) || !File.Exists(Path.Combine(root, "scripts", "verify_integration.py")) ||
                Environment.GetEnvironmentVariable("AUTOORG_LIVE") != "1")
                return Missing("Use --builtin dotnet with AUTOORG_TCK_ROOT, AUTOORG_LIVE=1 and dedicated Foundry settings for both hosts.");
            directory ??= Path.Combine(Path.GetTempPath(), "aorg-live-" + Guid.NewGuid().ToString("N"));
            var start = new ProcessStartInfo("python") { UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = root,
                ArgumentList = { Path.Combine(root, "scripts", "verify_integration.py"), Path.GetFullPath(directory) } };
            try
            {
                using var child = Process.Start(start)!;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(4));
                using var registration = deadline.Token.Register(() => { if (!child.HasExited) child.Kill(true); });
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                await child.WaitForExitAsync();
                await stderr;
                ct.ThrowIfCancellationRequested();
                var status = (await stdout).Trim();
                if (child.ExitCode == 2)
                    return Missing("Check AUTOORG_LIVE_ENDPOINT, AUTOORG_LIVE_KEY, Python packages and compiled .NET test and CLI projects.");
                string[] checks = ["Foundry tool schema, arguments and AGENT_ERROR", "Priced usage and budget denial", "local_dir restart, isolation and cleanup"];
                var verdict = child.ExitCode == 0 && status == "PASS MAF LangGraph"
                    ? Result(checks)
                    : status == "OPERATIONAL" ? Missing("Live backend unavailable. See integration.json.")
                    : Result(checks[..(status switch { "CONTRACT L2" => 1, "CONTRACT L3" => 2, _ => 0 })],
                        "Integration contract failed. See integration.json.");
                return verdict with { Evidence = Path.GetFullPath(directory) };
            }
            catch (System.ComponentModel.Win32Exception) { return Missing("Install Python on PATH."); }
        }
        if (profile == "interoperable")
        {
            var targets = new List<string> { "--interop" };
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--json") continue;
                if (args[i] == "--profile") { i++; continue; }
                targets.Add(args[i]);
            }
            if (!targets.Contains("--store") || args.Count(a => a is "--builtin" or "--adapter") != 2)
                return Missing("Supply two distinct targets, --store postgres and both AUTOORG_PERSISTENCE_POSTGRES and AUTOORG_PERSISTENCE_POSTGRES_DSN.");
            for (int i = 1; i < targets.Count; i += 2)
            {
                if (targets[i] is not ("--builtin" or "--adapter")) continue;
                if (targets[i] == "--builtin" && targets[i+1] != "dotnet")
                    return Missing("Use a portable handoff peer. Orleans is unsupported.");
                await using var handoffPeer = targets[i] == "--builtin"
                    ? CertificationWorker.Start() : new StdioRuntimeTckAdapter(targets[i+1]);
                var hello = await RuntimeCertificationHarness.HelloAsync(handoffPeer, ct);
                if (!hello.Capabilities.Contains("handoff_postgres"))
                    return Missing("Both TCK 4.0 peers must advertise handoff_postgres.");
            }
            var output = new StringWriter();
            var errors = new StringWriter();
            var rc = await InteropCommand.RunAsync(targets.ToArray(), output, errors, ct);
            var lines = output.ToString().Split('\n').Where(s => s.StartsWith("PASS ")).ToArray();
            var evidence = output.ToString().Split('\n')[0];
            var success = rc == 0 && lines.Distinct().Count() == 6;
            return (success ? Result(lines) : Result(lines.Take(5).ToArray(), errors.ToString().Trim(), lines.Length == 0))
                with { Evidence = evidence };
        }
        if (profile == "distributed")
        {
            if (builtin != "orleans" || adapter != null || !faults)
                return Missing("Use --builtin orleans --faults with disposable AUTOORG_ORLEANS_REDIS and AUTOORG_TCK_ROOT pointing to a trusted checkout.");
            var root = Environment.GetEnvironmentVariable("AUTOORG_TCK_ROOT");
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ||
                !File.Exists(Path.Combine(root, "scripts", "verify_orleans_failover.py")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUTOORG_ORLEANS_REDIS")))
                return Missing("Set AUTOORG_TCK_ROOT to an absolute trusted checkout and AUTOORG_ORLEANS_REDIS to disposable Redis. Install Python and .NET 10.");
            directory ??= Path.Combine(Path.GetTempPath(), "aorg-faults-" + Guid.NewGuid().ToString("N"));
            if (Path.Exists(directory)) throw new ArgumentException("Choose a fresh --report-dir.");
            var start = new ProcessStartInfo("python") { UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = root,
                ArgumentList = { Path.Combine(root,"scripts","verify_orleans_failover.py"), "--report-dir", Path.GetFullPath(directory) } };
            try
            {
                using var child = Process.Start(start)!;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                using var registration = deadline.Token.Register(() => { if (!child.HasExited) child.Kill(true); });
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                await child.WaitForExitAsync();
                await stderr;
                ct.ThrowIfCancellationRequested();
                var lines = (await stdout).Split('\n', StringSplitOptions.TrimEntries);
                string[] expected = ["PASS tool retry and ordered suffix", "PASS approval after owner loss", "PASS Tick after owner loss"];
                var verified = expected.TakeWhile(line => lines.Count(l => l == line) == 1).ToArray();
                return (child.ExitCode == 0 && verified.Length == expected.Length ? Result(verified)
                    : Result([], "Two-silo owner-loss verification failed. Inspect the private report directory.")) with { Evidence = Path.GetFullPath(directory) };
            }
            catch (System.ComponentModel.Win32Exception) { return Missing("Install Python on PATH."); }
        }
        if (builtin == "orleans") return Missing("Orleans loopback has separate checks. Select a portable adapter.");
        if ((builtin == null) == (adapter == null) || builtin is not (null or "dotnet")) throw new ArgumentException(Usage);
        await using var peer = builtin == null ? new StdioRuntimeTckAdapter(adapter!) : CertificationWorker.Start();
        var report = await RuntimeCertificationHarness.RunAsync(peer, suite, ct, profile, n => CapabilityCommand.Required([n]));
        return report with { Profile = profile, Unavailable = report.Suites.Any(s => s.Checks.Any(c => c.Name.StartsWith("Requires "))), Passed = report.Passed && report.TotalChecks > 0 &&
            (suite != null || definition.Required.ToHashSet().SetEquals(report.Suites.SelectMany(s => s.Checks.Select(c => c.Id)))) };
    }
}
