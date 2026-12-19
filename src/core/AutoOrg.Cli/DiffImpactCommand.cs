using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

/// <summary>`aorg diff --impact`: terminal, JSON and Markdown (PR summary) rendering of a <see cref="PolicyImpactReport"/>.</summary>
internal static class DiffImpactCommand
{
    public const string Usage =
        "aorg diff <old.aorg> <new.aorg> [--impact [--trace [<flight.jsonl> [--bindings <file.toml>]]] [--json] [--json-out <file>] [--markdown <file>] [--max-states N]\n" +
        "      [--fail-on confirmed|review] [--old-label <name>] [--new-label <name>]]\n" +
        "  Compare contract_sha256 & law_sha256 to classify safe hot-swap vs breaking contract redeploy.\n" +
        "  --impact also re-checks every baseline (old) verify claim against the new org with the model checker and reports\n" +
        "  what becomes possible even when both versions pass: violated or withdrawn guarantees (with source-linked traces),\n" +
        "  new permissions, lost approval gates, changed routing, and reduced proof scope or coverage. Each finding is\n" +
        "  confirmed (concrete trace), potential (structural), bounded (holds within the baseline bounds) or unsupported\n" +
        "  (not comparable). --trace prints guards and state changes. With a replay file, also estimate historical impact\n" +
        "  with the same optional tunable and tool-cost overrides on both sides. --json prints the structured report;\n" +
        "  --json-out / --markdown write it (Markdown is a PR-ready summary). --fail-on exits 1 on confirmed changes, or on\n" +
        "  anything needing review. --old-label/--new-label name the files in output (e.g. repo paths for temp checkouts).";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ToJson(PolicyImpactReport report) => JsonSerializer.Serialize(report, Json);

    public static void RenderText(TextWriter w, CliTheme t, PolicyImpactReport r, bool fullTrace)
    {
        w.WriteLine();
        var verdict = r.Verdict switch
        {
            ImpactVerdicts.BehaviorChanged => t.Fail(r.Verdict),
            ImpactVerdicts.ReviewRequired => t.Warn(r.Verdict),
            _ => t.Pass(r.Verdict)
        };
        w.WriteLine($"{t.Bold("Behavioral impact:")} {verdict} {t.Dim(Counts(r))}");
        if (r.Replay is { } replay) w.WriteLine(ReplaySummary(replay));
        foreach (var g in r.Guarantees.Where(g => g.Status == ImpactStatus.Confirmed))
        {
            w.WriteLine($"  {t.Fail("CONFIRMED")} {g.Verify}.{g.Name} [{g.Kind}] {t.Dim(Where(g.BaselineLocation))}");
            w.WriteLine($"      baseline: {g.BaselineText}");
            if (g.Declaration == "changed") w.WriteLine($"      candidate now declares: {g.CandidateText}");
            w.WriteLine($"      {g.Detail}");
            if (g.Trace is { } trace) RenderTrace(w, t, trace, fullTrace);
        }
        foreach (var g in r.Guarantees.Where(g => g.Status != ImpactStatus.Confirmed).OrderBy(g => Rank(g.Status)))
            w.WriteLine($"  {Badge(t, g.Status)} {g.Verify}.{g.Name} [{g.Kind}, {g.Declaration}] {g.Detail} {t.Dim(Where(g.BaselineLocation))}");
        foreach (var f in r.Findings.OrderBy(f => Rank(f.Status)))
        {
            var where = string.Join(" -> ", new[] { f.BaselineLocation, f.CandidateLocation }.Where(l => l is not null).Select(l => l!.ToString()));
            w.WriteLine($"  {Badge(t, f.Status)} [{f.Category}] {f.Title}{(f.Detail.Length > 0 ? $": {f.Detail}" : "")} {t.Dim(where)}");
        }
        foreach (var l in r.Limitations) w.WriteLine(t.Dim($"  note: {l}"));
    }

    private static void RenderTrace(TextWriter w, CliTheme t, ImpactTrace trace, bool full)
    {
        if (trace.ViolatedExpression is not null)
        {
            var binds = trace.Bindings.Count == 0 ? "" : $" [{string.Join(", ", trace.Bindings.Select(kv => $"{kv.Key}={kv.Value}"))}]";
            w.WriteLine($"      {(trace.Instance is null ? "" : trace.Instance + " ")}violates {trace.ViolatedExpression}{t.Dim(binds)}");
        }
        foreach (var s in trace.Steps)
        {
            if (s.Index - 1 == trace.LoopStartIndex) w.WriteLine(t.Dim("      -- loop starts --"));
            w.WriteLine($"      {t.Dim($"Step {s.Index}:")} [{t.Yellow(s.Principal)}] {s.Action} {t.Dim(Where(s.Location))}");
            if (!full) continue;
            foreach (var g in s.Guards)
            {
                var binds = g.Bindings.Count == 0 ? "" : $" [{string.Join(", ", g.Bindings.Select(kv => $"{kv.Key}={kv.Value}"))}]";
                w.WriteLine($"          {(g.Passed ? "✓" : "✗")} {g.Kind} {g.Expression}{t.Dim(binds)} {t.Dim(Where(g.Location))}");
            }
            foreach (var c in s.Changes) w.WriteLine($"          {c}");
        }
    }

    private static string Badge(CliTheme t, string status) => status switch
    {
        ImpactStatus.Confirmed => t.Fail("CONFIRMED  "),
        ImpactStatus.Potential => t.Warn("POTENTIAL  "),
        ImpactStatus.Unsupported => t.Warn("UNSUPPORTED"),
        _ => t.Dim("BOUNDED    ")
    };

    private static int Rank(string status) => status switch
    {
        ImpactStatus.Confirmed => 0, ImpactStatus.Potential => 1, ImpactStatus.Unsupported => 2, _ => 3
    };

    private static string Where(ImpactSource? s) => s is null ? "" : $"({s})";

    private static string Counts(PolicyImpactReport r) =>
        $"(confirmed={r.Count(ImpactStatus.Confirmed)}, potential={r.Count(ImpactStatus.Potential)}, " +
        $"unsupported={r.Count(ImpactStatus.Unsupported)}, bounded={r.Count(ImpactStatus.Bounded)})";

    private static string ReplaySummary(CounterfactualReport replay)
    {
        var p = replay.Population;
        var c = replay.Costs;
        var priced = c.Lines.Any(l => l.UnitUsd is not null)
            ? FormattableString.Invariant($"priced calls USD {c.BaselinePricedUsd:0.######} -> {c.CandidatePricedUsd:0.######}; ")
            : "";
        return $"Historical replay (estimate, not proof): {p.Changed}/{p.Correlations} changed, {p.Unchanged} unchanged, " +
            $"{p.Uncertain} uncertain, {p.Incompatible} incompatible, {p.IncompleteTrace} incomplete. " +
            $"Approval requests {c.BaselineApprovals} -> {c.CandidateApprovals}; {priced}unpriced calls {c.BaselineUnpricedCalls} -> {c.CandidateUnpricedCalls}." +
            (replay.Trace.Truncated ? $" Only the last {replay.Trace.Records} turns were compared." : "");
    }

    // ------------------------------------------------------------------ Markdown

    /// <summary>
    /// PR-summary Markdown. Everything derived from the specs (names, expressions, prompts, file labels) is untrusted and is
    /// rendered through <see cref="Code"/> or <see cref="Text"/>, which neutralise Markdown/HTML, mentions and line breaks.
    /// </summary>
    public static string RenderMarkdown(PolicyImpactReport r, string oldLabel, string newLabel)
    {
        var sb = new StringBuilder();
        var icon = r.Verdict switch
        {
            ImpactVerdicts.BehaviorChanged => "🔴",
            ImpactVerdicts.ReviewRequired => "🟡",
            _ => "🟢"
        };
        sb.AppendLine();
        sb.AppendLine($"### {icon} Behavioral policy diff: {Code(newLabel)}");
        sb.AppendLine();
        sb.AppendLine($"**{r.Verdict}** — baseline {Code(oldLabel)} ({Code($"{r.BaselineOrg} v{r.BaselineVersion}")}) → candidate {Code($"{r.CandidateOrg} v{r.CandidateVersion}")}. " +
                      $"Upgrade classification: {Code(r.UpgradeClassification)}.");
        sb.AppendLine();
        sb.AppendLine("| Confirmed | Potential | Unsupported | Bounded |");
        sb.AppendLine("|---|---|---|---|");
        sb.AppendLine($"| {r.Count(ImpactStatus.Confirmed)} | {r.Count(ImpactStatus.Potential)} | {r.Count(ImpactStatus.Unsupported)} | {r.Count(ImpactStatus.Bounded)} |");
        sb.AppendLine();
        if (r.Replay is { } replay)
        {
            sb.AppendLine(ReplaySummary(replay));
            sb.AppendLine();
        }

        var confirmed = r.Guarantees.Where(g => g.Status == ImpactStatus.Confirmed).ToList();
        if (confirmed.Count > 0)
        {
            sb.AppendLine("#### Confirmed behavior changes");
            sb.AppendLine();
            foreach (var g in confirmed)
            {
                sb.AppendLine($"- **{Text(g.Verify)}.{Text(g.Name)}** ({Text(g.Kind)}, {Text(g.Declaration)}) {Loc(g.BaselineLocation)}");
                sb.AppendLine($"  - Baseline guarantee: {Code(g.BaselineText)}");
                if (g.Declaration == "changed" && g.CandidateText is not null)
                    sb.AppendLine($"  - Candidate now declares: {Code(g.CandidateText)}");
                sb.AppendLine($"  - {Rich(g.Detail)}");
                if (g.Trace is { } trace)
                {
                    sb.AppendLine($"  <details><summary>Counterexample ({trace.Steps.Count} steps)</summary>");
                    sb.AppendLine();
                    if (trace.ViolatedExpression is not null)
                        sb.AppendLine($"  {(trace.Instance is null ? "" : Code(trace.Instance) + " ")}violates {Code(trace.ViolatedExpression)}" +
                                      (trace.Bindings.Count == 0 ? "" : " with " + Code(string.Join(", ", trace.Bindings.Select(kv => $"{kv.Key}={kv.Value}")))));
                    sb.AppendLine();
                    foreach (var s in trace.Steps)
                        sb.AppendLine($"  {s.Index}. {Code(s.Principal)} {Code(s.Action)} {Loc(s.Location)}");
                    sb.AppendLine();
                    sb.AppendLine("  </details>");
                }
            }
            sb.AppendLine();
        }

        Section(sb, "Potential behavior changes", r, ImpactStatus.Potential);
        Section(sb, "Not compared (unsupported)", r, ImpactStatus.Unsupported);

        var bounded = r.Guarantees.Where(g => g.Status == ImpactStatus.Bounded).ToList();
        if (bounded.Count > 0)
        {
            sb.AppendLine($"<details><summary>{bounded.Count} baseline guarantee(s) still hold within the baseline bounds</summary>");
            sb.AppendLine();
            foreach (var g in bounded) sb.AppendLine($"- {Text(g.Verify)}.{Text(g.Name)}: {Code(g.BaselineText)}");
            sb.AppendLine();
            sb.AppendLine("</details>");
            sb.AppendLine();
        }
        foreach (var l in r.Limitations) sb.AppendLine($"> {Rich(l)}");
        sb.AppendLine();
        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title, PolicyImpactReport r, string status)
    {
        var gs = r.Guarantees.Where(g => g.Status == status).ToList();
        var fs = r.Findings.Where(f => f.Status == status).ToList();
        if (gs.Count + fs.Count == 0) return;
        sb.AppendLine($"#### {title}");
        sb.AppendLine();
        foreach (var g in gs)
            sb.AppendLine($"- **{Text(g.Verify)}.{Text(g.Name)}** ({Text(g.Kind)}, {Text(g.Declaration)}): {Rich(g.Detail)} {Loc(g.BaselineLocation)}");
        foreach (var f in fs)
            sb.AppendLine($"- [{Text(f.Category)}] {Rich(f.Title)}{(f.Detail.Length > 0 ? ": " + Rich(f.Detail) : "")} {Loc(f.BaselineLocation)}{(f.BaselineLocation is not null && f.CandidateLocation is not null ? " → " : "")}{Loc(f.CandidateLocation)}");
        sb.AppendLine();
    }

    /// <summary>
    /// Text whose `backtick` spans (inserted by the analyzer around names and expressions) render as code. Every segment is
    /// still escaped on its own, so an untrusted backtick can only mis-split the spans, never inject Markdown.
    /// </summary>
    internal static string Rich(string value)
    {
        var parts = Clean(value).Split('`');
        if (parts.Length % 2 == 0) return Text(value);
        var sb = new StringBuilder();
        for (int i = 0; i < parts.Length; i++)
            sb.Append(i % 2 == 0 ? Escape(parts[i]) : Code(parts[i]));
        return sb.ToString();
    }

    private static string Loc(ImpactSource? s) => s is null ? "" : Code(s.ToString());

    private const int MaxLen = 300;

    /// <summary>Inline code span safe for untrusted text: no line breaks or control characters, fenced past any backtick run.</summary>
    internal static string Code(string value)
    {
        var s = Clean(value);
        if (s.Length == 0) return "";
        int longest = 0, run = 0;
        foreach (var ch in s) { run = ch == '`' ? run + 1 : 0; longest = Math.Max(longest, run); }
        var fence = new string('`', longest + 1);
        var pad = s.StartsWith('`') || s.EndsWith('`') ? " " : "";
        return $"{fence}{pad}{s}{pad}{fence}";
    }

    /// <summary>Plain Markdown text with structural characters escaped and HTML/mentions neutralised.</summary>
    internal static string Text(string value) => Escape(Clean(value));

    private static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is '\\' or '`' or '*' or '_' or '[' or ']' or '(' or ')' or '#' or '|' or '!' or '~' or '>' or '<' or '&' or '@')
            {
                sb.Append(ch switch { '<' => "&lt;", '>' => "&gt;", '&' => "&amp;", '@' => "@\u200B", _ => "\\" + ch });
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string Clean(string value)
    {
        var sb = new StringBuilder(Math.Min(value.Length, MaxLen + 1));
        foreach (var ch in value)
        {
            if (sb.Length >= MaxLen) { sb.Append('…'); break; }
            sb.Append(char.IsControl(ch) || ch is '\u2028' or '\u2029' ? ' ' : ch);
        }
        return sb.ToString().Trim();
    }
}
