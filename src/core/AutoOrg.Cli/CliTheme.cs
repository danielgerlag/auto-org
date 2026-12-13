using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoOrg.Cli;

/// <summary>
/// Zero-dependency, TTY-aware ANSI terminal theme, live spinner, parse-error source highlighter,
/// and command typo suggester. Automatically emits pure plain text whenever output is redirected,
/// captured by tests (StringWriter), `--no-color`/`--json` is set, or `NO_COLOR` is defined.
/// </summary>
internal sealed partial class CliTheme
{
    public static string Version => ResolveVersion(typeof(AorgCliRunner).Assembly);

    public static string ResolveVersion(Assembly asm)
    {
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0-dev";
    }

    public bool Enabled { get; }
    private readonly TextWriter _writer;

    public CliTheme(TextWriter writer, bool forceNoColor = false)
    {
        _writer = writer;
        bool isInteractiveConsole =
            (ReferenceEquals(writer, Console.Out) && !Console.IsOutputRedirected)
            || (ReferenceEquals(writer, Console.Error) && !Console.IsErrorRedirected);
        bool noColorEnv = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        bool dumbTerm = string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);
        Enabled = isInteractiveConsole && !forceNoColor && !noColorEnv && !dumbTerm;
    }

    private string Wrap(string code, string text) => Enabled ? $"\x1b[{code}m{text}\x1b[0m" : text;

    public string Bold(string s) => Wrap("1", s);
    public string Dim(string s) => Wrap("2", s);
    public string Red(string s) => Wrap("31", s);
    public string BoldRed(string s) => Wrap("1;31", s);
    public string Green(string s) => Wrap("32", s);
    public string BoldGreen(string s) => Wrap("1;32", s);
    public string Yellow(string s) => Wrap("33", s);
    public string BoldYellow(string s) => Wrap("1;33", s);
    public string Cyan(string s) => Wrap("36", s);
    public string BoldCyan(string s) => Wrap("1;36", s);
    public string Magenta(string s) => Wrap("35", s);

    public string Pass(string s = "PASS") => BoldGreen(s);
    public string Fail(string s = "FAIL") => BoldRed(s);
    public string Warn(string s = "WARN") => BoldYellow(s);

    /// <summary>
    /// Runs an async task with a live animated braille spinner when writing to an interactive TTY;
    /// runs silently with zero extra output when redirected or in tests.
    /// </summary>
    public async Task<T> RunWithSpinnerAsync<T>(string label, Func<Task<T>> work, CancellationToken ct = default)
    {
        if (!Enabled)
            return await work().ConfigureAwait(false);

        string[] frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
        using var spinCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var spinTask = Task.Run(async () =>
        {
            int idx = 0;
            try
            {
                while (!spinCts.IsCancellationRequested)
                {
                    var elapsed = sw.Elapsed.TotalSeconds >= 0.5 ? $" {Dim($"({sw.Elapsed.TotalSeconds:0.0}s)")}" : "";
                    _writer.Write($"\r\x1b[2K{Cyan(frames[idx++ % frames.Length])} {label}{elapsed}");
                    await _writer.FlushAsync().ConfigureAwait(false);
                    await Task.Delay(80, spinCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            await spinCts.CancelAsync().ConfigureAwait(false);
            try { await spinTask.ConfigureAwait(false); } catch { }
            _writer.Write("\r\x1b[2K");
            await _writer.FlushAsync().ConfigureAwait(false);
        }
    }

    [GeneratedRegex(@"Line\s+(\d+):", RegexOptions.IgnoreCase)]
    private static partial Regex LineNumberRegex();

    /// <summary>
    /// Formats a FormatException from AorgParser with surrounding `.aorg` source context when the file is available.
    /// </summary>
    public string FormatParseError(string? specPath, Exception ex)
    {
        var sb = new StringBuilder();
        sb.Append(BoldRed("error:")).Append(' ').Append(ex.Message);
        if (string.IsNullOrWhiteSpace(specPath) || !File.Exists(specPath))
            return sb.ToString();

        var m = LineNumberRegex().Match(ex.Message);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int errLine) || errLine < 1)
            return sb.ToString();

        try
        {
            var lines = File.ReadAllLines(specPath);
            if (errLine > lines.Length) return sb.ToString();
            sb.AppendLine();
            sb.Append("  ").Append(Dim($"--> {specPath}:{errLine}"));
            int start = Math.Max(1, errLine - 1);
            int end = Math.Min(lines.Length, errLine + 1);
            int width = end.ToString().Length;
            for (int ln = start; ln <= end; ln++)
            {
                sb.AppendLine();
                var marker = ln == errLine ? BoldRed(">") : " ";
                var num = ln.ToString().PadLeft(width);
                var codeLine = lines[ln - 1];
                sb.Append($"  {marker} {Dim(num)} {Dim("|")} {(ln == errLine ? Bold(codeLine) : codeLine)}");
            }
        }
        catch { }
        return sb.ToString();
    }

    public static string? SuggestCommand(string input, IEnumerable<string> candidates)
    {
        string? best = null;
        int bestDist = int.MaxValue;
        foreach (var c in candidates)
        {
            int d = Levenshtein(input, c);
            if (d < bestDist)
            {
                bestDist = d;
                best = c;
            }
        }
        return bestDist <= 2 ? best : null;
    }

    private static int Levenshtein(string a, string b)
    {
        var dp = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) dp[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) dp[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[i, j] = Math.Min(
                    Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1),
                    dp[i - 1, j - 1] + cost);
            }
        }
        return dp[a.Length, b.Length];
    }
}
