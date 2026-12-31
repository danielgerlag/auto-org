using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AutoOrg.Verify.Induction;

/// <summary>An SMT-LIB2 solver the prover can drive interactively over stdin/stdout.</summary>
public sealed record SmtSolverInfo(string Kind, string Executable, string Description);

public enum SmtSat { Sat, Unsat, Unknown }

public sealed class SmtSolverException(string message) : Exception(message);

/// <summary>
/// Finds an SMT-LIB2 solver without adding any native dependency to the .NET verifier:
/// <list type="number">
/// <item><c>AORG_SMT_SOLVER</c> — path to a <c>z3</c>/<c>cvc5</c>/<c>python</c> executable (<c>none</c> disables solving).</item>
/// <item>Bundled Z3 in standalone aorg releases.</item>
/// <item><c>z3</c> on PATH (driven with <c>-in -smt2</c>).</item>
/// <item><c>cvc5</c> on PATH.</item>
/// <item>A Python on PATH with the <c>z3-solver</c> package (<c>pip install z3-solver</c> / <c>autoorg-core[z3]</c>).</item>
/// </list>
/// </summary>
public static class SmtSolverLocator
{
    public const string EnvVar = "AORG_SMT_SOLVER";

    public static SmtSolverInfo? Locate(out string reason) => Locate(out reason, z3Only: false);

    internal static SmtSolverInfo? Locate(out string reason, bool z3Only)
    {
        var configured = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (configured.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"{EnvVar}=none disables the SMT solver.";
                return null;
            }
            var resolved = File.Exists(configured) ? configured : FindOnPath(configured);
            if (resolved is null)
            {
                reason = $"{EnvVar}='{configured}' does not point to an executable.";
                return null;
            }
            var name = Path.GetFileNameWithoutExtension(resolved).ToLowerInvariant();
            reason = "";
            if (name.Contains("cvc5", StringComparison.Ordinal)) return new SmtSolverInfo("cvc5", resolved, $"cvc5 ({resolved})");
            if (name.StartsWith("python", StringComparison.Ordinal))
            {
                var v = ProbePythonZ3(resolved);
                if (v is null)
                {
                    reason = $"{EnvVar}='{configured}' is a Python without the `z3-solver` package.";
                    return null;
                }
                return new SmtSolverInfo("python-z3", resolved, $"z3 {v} via Python z3-solver ({resolved})");
            }
            return new SmtSolverInfo("z3", resolved, $"z3 ({resolved})");
        }

        try
        {
            using var resource = BundledZ3.Open();
            if (resource != null)
            {
                reason = "";
                return BundledZ3.Extract(resource, BundledZ3.CacheRoot());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            reason = $"Cannot prepare bundled Z3: {e.Message} Set AORG_SOLVER_CACHE to a private writable directory.";
            return null;
        }

        if (FindOnPath("z3") is { } z3)
        {
            reason = "";
            return new SmtSolverInfo("z3", z3, $"z3 ({z3})");
        }
        if (!z3Only && FindOnPath("cvc5") is { } cvc5)
        {
            reason = "";
            return new SmtSolverInfo("cvc5", cvc5, $"cvc5 ({cvc5})");
        }
        foreach (var py in new[] { "python3", "python" })
        {
            var exe = FindOnPath(py);
            if (exe is null) continue;
            var version = ProbePythonZ3(exe);
            if (version is not null)
            {
                reason = "";
                return new SmtSolverInfo("python-z3", exe, $"z3 {version} via Python z3-solver ({exe})");
            }
        }
        reason = "No SMT solver found: install `z3` (https://github.com/Z3Prover/z3/releases) or `cvc5` on PATH, " +
                 "or `pip install z3-solver`, or set AORG_SMT_SOLVER to a solver executable.";
        return null;
    }

    private static string? ProbePythonZ3(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import z3; print(z3.get_version_string())");
            using var p = Process.Start(psi);
            if (p is null) return null;
            var outTask = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(20_000)) { try { p.Kill(true); } catch { } return null; }
            return p.ExitCode == 0 ? outTask.GetAwaiter().GetResult().Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    internal static string? FindOnPath(string exe)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var names = OperatingSystem.IsWindows() ? new[] { exe + ".exe", exe } : new[] { exe };
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir, name);
                    // Zero-byte files are Windows Store app-execution aliases, not real executables.
                    if (File.Exists(candidate) && new FileInfo(candidate).Length > 0) return candidate;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }
}

/// <summary>
/// One interactive solver process. Commands are SMT-LIB2 text; each exchange is terminated by an
/// <c>(echo ...)</c> sentinel so responses can be read without guessing.
/// </summary>
public sealed class SmtSession : IDisposable
{
    private const string Sentinel = "@@AORG_SMT_DONE@@";
    private const string PythonRepl = """
import sys, z3
ctx = z3.Context()
buf = []
for line in sys.stdin:
    if line.strip() == '@@AORG_SMT_EXEC@@':
        cmd = ''.join(buf)
        buf = []
        if cmd.lstrip().startswith('(reset)'):
            ctx = z3.Context()
        try:
            out = z3.Z3_eval_smtlib2_string(ctx.ref(), cmd)
        except Exception as e:
            out = '(error "' + str(e).replace('"', "'").replace('\n', ' ') + '")\n'
        sys.stdout.write(out)
        if not out.endswith('\n'):
            sys.stdout.write('\n')
        sys.stdout.flush()
    else:
        buf.append(line)
""";

    private readonly SmtSolverInfo _info;
    private readonly Process _proc;
    private readonly int _timeoutMs;
    private bool _dead;
    // AORG_SMT_LOG=<file>: append every SMT-LIB2 command sent to the solver (auditable proof obligations).
    private readonly string? _log = Environment.GetEnvironmentVariable("AORG_SMT_LOG") is { Length: > 0 } l ? l : null;

    public SmtSolverInfo Info => _info;
    public int QueryCount { get; private set; }

    private SmtSession(SmtSolverInfo info, Process proc, int timeoutMs)
    {
        _info = info;
        _proc = proc;
        _timeoutMs = timeoutMs;
    }

    public static SmtSession Start(SmtSolverInfo info, int timeoutMs = 30_000)
    {
        var psi = new ProcessStartInfo(info.Executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false)
        };
        switch (info.Kind)
        {
            case "z3":
                psi.ArgumentList.Add("-in");
                psi.ArgumentList.Add("-smt2");
                break;
            case "cvc5":
                psi.ArgumentList.Add("--lang=smt2");
                psi.ArgumentList.Add("--incremental");
                psi.ArgumentList.Add("--produce-models");
                psi.ArgumentList.Add("--produce-unsat-cores");
                break;
            case "python-z3":
                psi.ArgumentList.Add("-u");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(PythonRepl);
                break;
            default:
                throw new SmtSolverException($"Unknown solver kind '{info.Kind}'.");
        }
        var proc = Process.Start(psi) ?? throw new SmtSolverException($"Could not start {info.Description}.");
        _ = Task.Run(() => { try { proc.StandardError.ReadToEnd(); } catch { } });
        var session = new SmtSession(info, proc, timeoutMs);
        session.Reset();
        return session;
    }

    /// <summary>Clears all declarations/assertions and re-applies session options.</summary>
    public void Reset(bool produceUnsatCores = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine("(reset)");
        if (_info.Kind != "cvc5")
        {
            sb.AppendLine("(set-option :produce-models true)");
            if (produceUnsatCores)
                sb.AppendLine("(set-option :produce-unsat-cores true)");
            sb.AppendLine(FormattableString.Invariant($"(set-option :timeout {_timeoutMs})"));
        }
        else
        {
            sb.AppendLine(FormattableString.Invariant($"(set-option :tlimit-per {_timeoutMs})"));
            sb.AppendLine("(set-logic ALL)");
        }
        Send(sb.ToString());
    }

    /// <summary>Sends declarations/assertions; throws on any solver error.</summary>
    public void Send(string commands)
    {
        var output = Exec(commands);
        ThrowOnError(output);
    }

    public SmtSat CheckSat(IReadOnlyCollection<string>? assumptions = null)
    {
        QueryCount++;
        var cmd = assumptions is { Count: > 0 } ? $"(check-sat-assuming ({string.Join(" ", assumptions)}))" : "(check-sat)";
        var output = Exec(cmd).Trim();
        ThrowOnError(output);
        var last = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        return last switch
        {
            "sat" => SmtSat.Sat,
            "unsat" => SmtSat.Unsat,
            _ => SmtSat.Unknown
        };
    }

    internal void Replay(string body, string expected, string file)
    {
        Reset(produceUnsatCores: false);
        var response = Exec(body + "(check-sat)\n").Trim();
        if (response != expected)
            throw new SmtSolverException($"{file}: expected {expected}, got '{response}'.");
    }

    /// <summary>Raw SMT-LIB values of <paramref name="terms"/> in the last satisfying model.</summary>
    public IReadOnlyList<SExpr> GetValues(IReadOnlyList<string> terms)
    {
        if (terms.Count == 0) return [];
        var results = new List<SExpr>(terms.Count);
        for (int i = 0; i < terms.Count; i += 64)
        {
            var chunk = terms.Skip(i).Take(64).ToList();
            var output = Exec($"(get-value ({string.Join(" ", chunk)}))");
            ThrowOnError(output);
            var parsed = SExpr.Parse(output);
            if (parsed.Count == 0 || parsed[0].Items is not { } pairs || pairs.Count != chunk.Count)
                throw new SmtSolverException($"Unexpected get-value response: {output}");
            foreach (var pair in pairs)
            {
                if (pair.Items is not { Count: 2 } kv) throw new SmtSolverException($"Unexpected get-value pair: {pair}");
                results.Add(kv[1]);
            }
        }
        return results;
    }

    public IReadOnlyList<string> GetUnsatCore()
    {
        var output = Exec(_info.Kind == "cvc5" ? "(get-unsat-assumptions)" : "(get-unsat-core)");
        ThrowOnError(output);
        var parsed = SExpr.Parse(output);
        if (parsed.Count == 0 || parsed[0].Items is not { } items) return [];
        return items.Where(i => i.Atom is not null).Select(i => i.Atom!).ToList();
    }

    private string Exec(string commands)
    {
        if (_dead) throw new SmtSolverException("Solver process is no longer running (previous timeout or crash).");
        if (_log is not null) File.AppendAllText(_log, commands.EndsWith('\n') ? commands : commands + "\n");
        var stdin = _proc.StandardInput;
        stdin.Write(commands);
        if (!commands.EndsWith('\n')) stdin.Write('\n');
        stdin.Write($"(echo \"{Sentinel}\")\n");
        if (_info.Kind == "python-z3") stdin.Write("@@AORG_SMT_EXEC@@\n");
        stdin.Flush();

        var sb = new StringBuilder();
        var readTask = Task.Run(() =>
        {
            while (true)
            {
                var line = _proc.StandardOutput.ReadLine();
                if (line is null) return false;
                if (line.Trim().Trim('"') == Sentinel) return true;
                sb.AppendLine(line);
            }
        });
        if (!readTask.Wait(_timeoutMs + 15_000))
        {
            Kill();
            throw new SmtSolverException($"Solver did not respond within {(_timeoutMs + 15_000) / 1000}s.");
        }
        if (!readTask.Result)
        {
            _dead = true;
            throw new SmtSolverException($"Solver process exited unexpectedly. Output: {sb}");
        }
        return sb.ToString();
    }

    private static void ThrowOnError(string output)
    {
        var idx = output.IndexOf("(error", StringComparison.Ordinal);
        if (idx >= 0) throw new SmtSolverException(output[idx..].Trim());
    }

    private void Kill()
    {
        _dead = true;
        try { _proc.Kill(entireProcessTree: true); } catch { }
    }

    public void Dispose()
    {
        try
        {
            if (!_dead && !_proc.HasExited)
            {
                _proc.StandardInput.Close();
                if (!_proc.WaitForExit(3_000)) Kill();
            }
        }
        catch { }
        _proc.Dispose();
    }
}

/// <summary>Minimal S-expression reader for solver responses.</summary>
public sealed class SExpr
{
    public string? Atom { get; }
    public bool IsString { get; }
    public IReadOnlyList<SExpr>? Items { get; }

    private SExpr(string? atom, bool isString, IReadOnlyList<SExpr>? items)
    {
        Atom = atom;
        IsString = isString;
        Items = items;
    }

    public override string ToString()
        => Items is null ? (IsString ? "\"" + Atom!.Replace("\"", "\"\"") + "\"" : Atom!) : "(" + string.Join(" ", Items) + ")";

    public static List<SExpr> Parse(string text)
    {
        int pos = 0;
        var result = new List<SExpr>();
        while (true)
        {
            SkipWs(text, ref pos);
            if (pos >= text.Length) break;
            result.Add(ParseOne(text, ref pos));
        }
        return result;
    }

    private static void SkipWs(string s, ref int pos)
    {
        while (pos < s.Length)
        {
            if (char.IsWhiteSpace(s[pos])) pos++;
            else if (s[pos] == ';') { while (pos < s.Length && s[pos] != '\n') pos++; }
            else break;
        }
    }

    private static SExpr ParseOne(string s, ref int pos)
    {
        SkipWs(s, ref pos);
        if (pos >= s.Length) throw new SmtSolverException("Unexpected end of solver output.");
        char c = s[pos];
        if (c == '(')
        {
            pos++;
            var items = new List<SExpr>();
            while (true)
            {
                SkipWs(s, ref pos);
                if (pos >= s.Length) throw new SmtSolverException("Unbalanced solver output.");
                if (s[pos] == ')') { pos++; break; }
                items.Add(ParseOne(s, ref pos));
            }
            return new SExpr(null, false, items);
        }
        if (c == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < s.Length)
            {
                if (s[pos] == '"')
                {
                    if (pos + 1 < s.Length && s[pos + 1] == '"') { sb.Append('"'); pos += 2; continue; }
                    pos++;
                    break;
                }
                sb.Append(s[pos++]);
            }
            return new SExpr(UnescapeSmtString(sb.ToString()), true, null);
        }
        if (c == '|')
        {
            int end = s.IndexOf('|', pos + 1);
            if (end < 0) end = s.Length - 1;
            var atom = s[(pos + 1)..end];
            pos = end + 1;
            return new SExpr(atom, false, null);
        }
        int start = pos;
        while (pos < s.Length && !char.IsWhiteSpace(s[pos]) && s[pos] != '(' && s[pos] != ')') pos++;
        return new SExpr(s[start..pos], false, null);
    }

    private static string UnescapeSmtString(string raw)
    {
        if (!raw.Contains("\\u", StringComparison.Ordinal)) return raw;
        var sb = new StringBuilder();
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 2 < raw.Length && raw[i + 1] == 'u')
            {
                int j = i + 2;
                string hex;
                if (raw[j] == '{')
                {
                    int close = raw.IndexOf('}', j);
                    if (close < 0) { sb.Append(raw[i]); continue; }
                    hex = raw[(j + 1)..close];
                    j = close + 1;
                }
                else
                {
                    if (j + 4 > raw.Length) { sb.Append(raw[i]); continue; }
                    hex = raw.Substring(j, 4);
                    j += 4;
                }
                if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp))
                {
                    sb.Append(char.ConvertFromUtf32(cp));
                    i = j - 1;
                    continue;
                }
            }
            sb.Append(raw[i]);
        }
        return sb.ToString();
    }

    /// <summary>Renders a model value (Bool / Real / FloatingPoint / String) in `.aorg`-like notation.</summary>
    public string Render()
    {
        if (Items is null) return IsString ? "\"" + Atom + "\"" : FormatAtom(Atom!);
        if (Items is [{ Atom: "_" }, { Atom: { } bv }, { Atom: "32" }] && bv.StartsWith("bv", StringComparison.Ordinal)
            && uint.TryParse(bv[2..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var u))
            return ((int)u).ToString(CultureInfo.InvariantCulture);
        if (TryEvalDouble(this, out var dbl))
        {
            if (double.IsNaN(dbl)) return "NaN";
            if (double.IsInfinity(dbl)) return dbl > 0 ? "+Infinity" : "-Infinity";
            return dbl.ToString("R", CultureInfo.InvariantCulture);
        }
        if (TryEvalReal(this, out var d)) return FormatNumber(d);
        return ToString();
    }

    /// <summary>Decodes `(fp #b.. #b.. #b..)` and `(_ +zero 11 53)`-style IEEE-754 double literals.</summary>
    private static bool TryEvalDouble(SExpr e, out double value)
    {
        value = 0;
        if (e.Items is not { Count: 4 } it) return false;
        if (it[0].Atom == "_" && it[2].Atom == "11" && it[3].Atom == "53")
        {
            switch (it[1].Atom)
            {
                case "+zero": value = 0.0; return true;
                case "-zero": value = -0.0; return true;
                case "+oo": value = double.PositiveInfinity; return true;
                case "-oo": value = double.NegativeInfinity; return true;
                case "NaN": value = double.NaN; return true;
            }
            return false;
        }
        if (it[0].Atom != "fp") return false;
        var bits = "";
        for (int i = 1; i <= 3; i++)
        {
            var a = it[i].Atom;
            if (a is null) return false;
            if (a.StartsWith("#b", StringComparison.Ordinal)) bits += a[2..];
            else if (a.StartsWith("#x", StringComparison.Ordinal))
                bits += string.Concat(a[2..].Select(ch => Convert.ToString(Convert.ToInt32(ch.ToString(), 16), 2).PadLeft(4, '0')));
            else return false;
        }
        if (bits.Length != 64) return false;
        value = BitConverter.Int64BitsToDouble(Convert.ToInt64(bits, 2));
        return true;
    }

    public bool TryGetBool(out bool value)
    {
        value = Atom == "true";
        return Items is null && !IsString && Atom is "true" or "false";
    }

    private static string FormatAtom(string atom)
    {
        // 32-bit bit-vector literals are runtime ints (two's complement).
        if (atom.StartsWith("#x", StringComparison.Ordinal) && atom.Length == 10
            && uint.TryParse(atom[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            return ((int)hex).ToString(CultureInfo.InvariantCulture);
        if (atom.StartsWith("#b", StringComparison.Ordinal) && atom.Length == 34)
            return ((int)Convert.ToUInt32(atom[2..], 2)).ToString(CultureInfo.InvariantCulture);
        return decimal.TryParse(atom, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? FormatNumber(d) : atom;
    }

    private static string FormatNumber(decimal d)
    {
        // Exact rendering: rounding could hide the very difference a counterexample relies on.
        return d == Math.Truncate(d)
            ? Math.Truncate(d).ToString(CultureInfo.InvariantCulture)
            : d.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    private static bool TryEvalReal(SExpr e, out decimal value)
    {
        value = 0;
        if (e.Items is null)
            return !e.IsString && decimal.TryParse(e.Atom, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        if (e.Items.Count == 2 && e.Items[0].Atom == "-" && TryEvalReal(e.Items[1], out var neg)) { value = -neg; return true; }
        if (e.Items.Count == 3 && e.Items[0].Atom == "/" && TryEvalReal(e.Items[1], out var a) && TryEvalReal(e.Items[2], out var b) && b != 0)
        {
            value = a / b;
            return true;
        }
        return false;
    }
}
