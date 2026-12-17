using System.Diagnostics;
using System.Text;

namespace AutoOrg.Verify.Induction;

internal static class AletheProof
{
    public static byte[] Check(byte[] problem, byte[]? supplied, int timeoutMs)
    {
        var temp = Directory.CreateTempSubdirectory("aorg-alethe-");
        try
        {
            File.WriteAllBytes(Path.Combine(temp.FullName, "query.smt2"), problem);
            if (supplied is null)
            {
                // With simplification disabled cvc5 1.5 emits a double-negation hole for guarded aborts.
                var output = Run("cvc5", temp, timeoutMs, "--lang=smt2", "--produce-proofs", "--dump-proofs",
                    "--proof-format-mode=alethe", "--proof-alethe-res-pivots", "--simplification=batch", "query.smt2")
                    .ReplaceLineEndings("\n");
                // cvc5 wraps the sequence of Alethe commands in a list; Carcara expects the commands alone.
                if (!output.StartsWith("unsat\n(\n", StringComparison.Ordinal) || !output.EndsWith("\n)", StringComparison.Ordinal))
                    throw new SmtSolverException("Expected unsat and a cvc5 Alethe proof.");
                supplied = Encoding.UTF8.GetBytes(output["unsat\n(\n".Length..^1]);
            }
            RequireFlatRefutation(supplied);
            File.WriteAllBytes(Path.Combine(temp.FullName, "query.alethe"), supplied);
            var verdict = Run("carcara", temp, timeoutMs, "check", "--no-color", "--strict", "query.alethe", "query.smt2");
            // Even in strict mode Carcara can exit successfully with "holey".
            if (verdict != "valid") throw new SmtSolverException($"Carcara did not validate the Alethe proof: {verdict}");
            return supplied;
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // Carcara 1.1.0 counts an empty clause inside an anchor as a refutation, even after
    // discharge. Accept only flat cvc5 commands, with no quoting or comments to hide delimiters.
    private static void RequireFlatRefutation(ReadOnlySpan<byte> proof)
    {
        const string unsupported = "Expected a flat Alethe proof with only assume and step commands.";
        int depth = 0, start = 0;
        bool endsInEmptyClause = false;
        for (int i = 0; i < proof.Length; i++)
        {
            var c = (char)proof[i];
            if (c is ' ' or '\t' or '\r' or '\n') continue;
            if (c is < '!' or > '~' or ';' or '"' or '|' or '\\')
                throw new SmtSolverException(unsupported);
            if (c == '(')
            {
                if (depth == 0) start = i;
                depth++;
                continue;
            }
            if (depth == 0) throw new SmtSolverException(unsupported);
            if (c != ')') continue;
            depth--;
            if (depth != 0) continue;

            var command = proof[start..i];
            endsInEmptyClause = false;
            if (command.StartsWith("(assume "u8)) continue;
            if (!command.StartsWith("(step "u8)) throw new SmtSolverException(unsupported);
            var step = command["(step "u8.Length..];
            int idEnd = step.IndexOf((byte)' ');
            endsInEmptyClause = idEnd > 0 && !step[..idEnd].ContainsAny("()\t\r\n"u8) &&
                step[idEnd..].StartsWith(" (cl) :rule "u8);
        }
        if (depth != 0 || !endsInEmptyClause)
            throw new SmtSolverException("Alethe proof must end in a root-level empty clause.");
    }

    private static string Run(string tool, DirectoryInfo temp, int timeoutMs, params string[] arguments)
    {
        var exe = SmtSolverLocator.FindOnPath(tool) ?? throw new SmtSolverException($"Alethe requires {tool} on PATH.");
        var start = new ProcessStartInfo(Path.GetFullPath(exe))
        {
            WorkingDirectory = temp.FullName, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new SmtSolverException($"Could not start {tool}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new SmtSolverException($"{tool} timed out after {timeoutMs}ms.");
        }
        var output = stdout.GetAwaiter().GetResult().Trim();
        var error = stderr.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0) throw new SmtSolverException($"{tool} exited with {process.ExitCode}: {error} {output}");
        return output;
    }
}
