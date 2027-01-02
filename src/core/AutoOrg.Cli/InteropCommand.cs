using System.Diagnostics;
using System.Text.Json;

namespace AutoOrg.Cli;

internal static class InteropCommand
{
    internal const string Usage = "aorg certify --interop <left> <right> --store postgres [--report-dir <fresh directory>]";

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        List<string[]> peers = [];
        string? directory = null, store = null;
        var self = CertificationWorker.Self("--handoff-v1");
        if (args.Count(x => x == "--interop") != 1) throw new ArgumentException(Usage);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--interop") continue;
            var option = args[i];
            var value = args[++i];
            switch (option)
            {
                case "--store" when store is null: store = value; break;
                case "--report-dir" when directory is null: directory = value; break;
                case "--builtin" when value == "dotnet": peers.Add(self); break;
                case "--adapter" when !string.IsNullOrWhiteSpace(value):
                    peers.Add([.. McpImportCommand.SplitCommandLine(value), "--handoff-v1"]);
                    break;
                default: throw new ArgumentException(Usage);
            }
        }
        if (peers.Count != 2 || peers[0].SequenceEqual(peers[1]) || store != "postgres")
            throw new ArgumentException(Usage);
        directory ??= Directory.CreateTempSubdirectory("aorg-interop-").FullName;
        output.WriteLine($"PostgreSQL handoff evidence: {Path.GetFullPath(directory)}");
        var start = new ProcessStartInfo("python")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-m", "autoorg_core.tck_interop", "--report-dir", directory }
        };
        start.Environment["AORG_HANDOFF_COMMANDS"] = JsonSerializer.Serialize(new { self, peers });
        try
        {
            using var process = Process.Start(start)!;
            var lines = process.StandardOutput.ReadToEndAsync();
            var diagnostics = process.StandardError.ReadToEndAsync();
            using var registration = ct.Register(() => { if (!process.HasExited) process.Kill(entireProcessTree: true); });
            await process.WaitForExitAsync();
            ct.ThrowIfCancellationRequested();
            var result = await lines;
            await diagnostics; // Untrusted provider diagnostics can contain credentials.
            output.Write(result);
            if (process.ExitCode == 0 && result.Split('\n').Count(line => line.StartsWith("PASS ")) == 6)
                return 0;
        }
        catch (System.ComponentModel.Win32Exception) { }
        error.WriteLine("Incomplete interoperability run. Check Python, autoorg-core[postgres], both handoff-v1 peers and disposable database settings.");
        return 1;
    }
}
