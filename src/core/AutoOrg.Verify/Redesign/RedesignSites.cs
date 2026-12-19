using AutoOrg.Core;

namespace AutoOrg.Verify.Redesign;

/// <summary>One structural change a candidate makes: which slot, where, and from what to what.</summary>
public sealed record RedesignChange(string Slot, string Kind, string Site, int Line, string From, string To)
{
    public override string ToString() => $"{Slot} ({Kind}) {Site} [line {Line}]: {From} -> {To}";
}

internal sealed record TextEdit(int Start, int Length, string Text);

/// <summary>A slot resolved against the baseline source: its current value, permitted options, and how to apply one.</summary>
internal sealed class ResolvedSlot
{
    public required RedesignSlot Slot { get; init; }
    public required string Site { get; init; }
    public required int Line { get; init; }
    public required string Current { get; init; }
    public required IReadOnlyList<string> Options { get; init; }
    public required Func<string, IReadOnlyList<TextEdit>> Edits { get; init; }
    public required Func<OrgSpec, string, OrgSpec> Apply { get; init; }
    public required string SiteKey { get; init; }

    public RedesignChange Change(string option) => new(Slot.Id, Slot.Kind, Site, Line, Current, option);
}

/// <summary>
/// Resolves redesign slots against a parsed baseline and applies chosen options both to the AST (the intended change)
/// and to the original source text (the reviewable artifact). Replacement text is always derived from the baseline itself
/// (an existing decision result, a declared actor or role name), never from free-form input.
/// </summary>
internal static class RedesignSites
{
    public static IReadOnlyList<ResolvedSlot> Resolve(OrgSpec spec, string source, RedesignSpace space)
    {
        var text = new SourceText(source);
        var resolved = new List<ResolvedSlot>();
        foreach (var slot in space.Slots)
        {
            var r = slot.Kind switch
            {
                RedesignSlotKinds.Route => ResolveRoute(spec, text, slot),
                RedesignSlotKinds.Delegate => ResolveDelegate(spec, text, slot),
                RedesignSlotKinds.Reviewer => ResolveReviewer(spec, text, slot),
                RedesignSlotKinds.Escalation => ResolveEscalation(spec, text, slot),
                _ => throw new RedesignException($"Slot '{slot.Id}' has unknown kind '{slot.Kind}'.")
            };
            if (resolved.FirstOrDefault(x => x.SiteKey == r.SiteKey) is { } dup)
                throw new RedesignException($"Slots '{dup.Slot.Id}' and '{slot.Id}' address the same site ({r.Site}).");
            resolved.Add(r);
        }
        return resolved;
    }

    /// <summary>Applies one option per slot (null = keep current) to the source text.</summary>
    public static string ApplyText(string source, IReadOnlyList<(ResolvedSlot Slot, string Option)> choices)
    {
        var edits = choices.SelectMany(c => c.Slot.Edits(c.Option)).OrderByDescending(e => e.Start).ToList();
        for (int i = 1; i < edits.Count; i++)
            if (edits[i].Start + edits[i].Length > edits[i - 1].Start)
                throw new RedesignException("Structural edits overlap; slots must address disjoint source sites.");
        var sb = new System.Text.StringBuilder(source);
        foreach (var e in edits)
        {
            sb.Remove(e.Start, e.Length);
            sb.Insert(e.Start, e.Text);
        }
        return sb.ToString();
    }

    public static OrgSpec ApplyAst(OrgSpec spec, IReadOnlyList<(ResolvedSlot Slot, string Option)> choices)
    {
        foreach (var (slot, option) in choices) spec = slot.Apply(spec, option);
        return spec;
    }

    private static ResolvedSlot ResolveRoute(OrgSpec spec, SourceText text, RedesignSlot slot)
    {
        int di = IndexOf(spec.Decisions, d => d.Name == slot.Decision, $"Slot '{slot.Id}': decision '{slot.Decision}' not found.");
        var dec = spec.Decisions[di];
        if (dec.HitPolicy is "utility" or "protocol")
            throw new RedesignException($"Slot '{slot.Id}': `{dec.HitPolicy}` decisions have no routable rows.");
        int ri = slot.Row!.Value - 1;
        if (ri >= dec.Rows.Count)
            throw new RedesignException($"Slot '{slot.Id}': decision '{dec.Name}' has {dec.Rows.Count} row(s), not {slot.Row}.");
        var row = dec.Rows[ri];
        if (ContainsTunable(row.Result))
            throw new RedesignException($"Slot '{slot.Id}': row {slot.Row} of '{dec.Name}' returns a tunable; tune it with `aorg learn`.");
        var span = RootSpan(row, slot);
        var current = AorgSyntax.Print(row.Result);

        var results = new Dictionary<string, Expr>(StringComparer.Ordinal);
        foreach (var r in dec.Rows)
            if (!ContainsTunable(r.Result)) results.TryAdd(AorgSyntax.Print(r.Result), r.Result);
        var options = new List<string>();
        foreach (var alt in slot.Alternatives)
        {
            var match = results.Keys.FirstOrDefault(k => k == alt || results[k] is LiteralExpr { Value: string s } && s == alt)
                ?? throw new RedesignException(
                    $"Slot '{slot.Id}': '{alt}' is not a result of decision '{dec.Name}' (routes: {string.Join(", ", results.Keys)}).");
            if (match != current && !options.Contains(match)) options.Add(match);
        }

        return new ResolvedSlot
        {
            Slot = slot,
            Site = $"decision {dec.Name} row {slot.Row}",
            SiteKey = $"route:{dec.Name}:{ri}",
            Line = span.Line,
            Current = current,
            Options = options,
            Edits = option =>
            {
                var (s, e) = text.Range(span);
                int arrow = Scanner.Find(text.Text, s, e, "=>");
                if (arrow < 0) throw new RedesignException($"Slot '{slot.Id}': cannot locate `=>` in {current}.");
                int start = Scanner.SkipWs(text.Text, arrow + 2, e);
                return [new TextEdit(start, e - start, option)];
            },
            Apply = (cur, option) =>
            {
                var d = cur.Decisions[di];
                var rows = d.Rows.ToList();
                rows[ri] = rows[ri] with { Result = results[option] };
                var decs = cur.Decisions.ToList();
                decs[di] = d with { Rows = rows };
                return cur with { Decisions = decs };
            }
        };
    }

    private static ResolvedSlot ResolveDelegate(OrgSpec spec, SourceText text, RedesignSlot slot)
    {
        var (ai, hi, stmt) = FindStmt<EmitStmt>(spec, slot, e => e.MsgType == slot.Message, $"emit {slot.Message}");
        var actor = spec.Actors[ai];
        if (stmt.Targets.Count != 1 || spec.Actors.All(a => a.Name != stmt.Targets[0]))
            throw new RedesignException($"Slot '{slot.Id}': only single-target actor-to-actor emits can be delegated.");
        var current = stmt.Targets[0];
        var options = new List<string>();
        foreach (var alt in slot.Alternatives)
        {
            var target = spec.Actors.FirstOrDefault(a => a.Name == alt)
                ?? throw new RedesignException($"Slot '{slot.Id}': '{alt}' is not a declared actor.");
            if (!target.Handlers.Any(h => h.HandlerKind == "message" && h.MsgType == stmt.MsgType && h.AllowedSources.Contains(actor.Name)))
                throw new RedesignException($"Slot '{slot.Id}': actor '{alt}' has no handler for {stmt.MsgType} from {actor.Name}.");
            if (alt != current && !options.Contains(alt)) options.Add(alt);
        }
        var span = RootSpan(stmt, slot);
        return new ResolvedSlot
        {
            Slot = slot,
            Site = $"{actor.Name}.on {slot.Handler}: emit {stmt.MsgType}",
            SiteKey = $"stmt:{span.Line}:{span.Column}",
            Line = span.Line,
            Current = current,
            Options = options,
            Edits = option =>
            {
                var (s, e) = text.Range(span);
                int arrow = Scanner.Find(text.Text, s, e, "->", last: true);
                if (arrow < 0) throw new RedesignException($"Slot '{slot.Id}': cannot locate `->` in emit.");
                int start = Scanner.SkipWs(text.Text, arrow + 2, e);
                return [Expect(text, slot, start, e, current, option)];
            },
            Apply = (cur, option) => ReplaceStmt(cur, ai, hi, stmt, stmt with { Targets = [option] })
        };
    }

    private static ResolvedSlot ResolveReviewer(OrgSpec spec, SourceText text, RedesignSlot slot)
    {
        var (ai, hi, stmt) = FindStmt<AssignRoleTaskStmt>(spec, slot, a => a.TaskName == slot.Task, $"assign {slot.Task}");
        var actor = spec.Actors[ai];
        // The parser canonicalizes `-> Role` to the singleton set `{Role}`.
        var current = stmt.RolesExpr switch
        {
            IdentExpr i => i.Name,
            SetLiteralExpr { Elements: [IdentExpr i] } => i.Name,
            _ => null
        };
        if (current is null || spec.Roles.All(r => r.Name != current))
            throw new RedesignException($"Slot '{slot.Id}': only `assign ... -> <Role>` with a single declared role can be redesigned.");
        var responders = actor.Handlers.Select((h, i) => (h, i))
            .Where(x => x.h.HandlerKind == "message" && x.h.MsgType == stmt.TaskName).ToList();
        if (responders.Count == 0)
            throw new RedesignException($"Slot '{slot.Id}': {actor.Name} has no handler for {stmt.TaskName} responses.");
        if (responders.Any(x => x.h.AllowedSources.Count != 1 || x.h.AllowedSources[0] != current))
            throw new RedesignException($"Slot '{slot.Id}': every {stmt.TaskName} response handler must accept exactly `from {current}`.");
        var options = ValidateRoles(spec, slot, current);
        var span = RootSpan(stmt, slot);
        var handlerSpans = responders.Select(x => RootSpan(x.h, slot)).ToList();
        return new ResolvedSlot
        {
            Slot = slot,
            Site = $"{actor.Name}.on {slot.Handler}: assign {stmt.TaskName}",
            SiteKey = $"stmt:{span.Line}:{span.Column}",
            Line = span.Line,
            Current = current,
            Options = options,
            Edits = option =>
            {
                var edits = new List<TextEdit>();
                var (s, e) = text.Range(span);
                int arrow = Scanner.Find(text.Text, s, e, "->");
                if (arrow < 0) throw new RedesignException($"Slot '{slot.Id}': cannot locate `->` in assign.");
                int start = Scanner.SkipWs(text.Text, arrow + 2, e);
                int onHash = Scanner.Find(text.Text, start, e, "on_hash", word: true);
                edits.Add(Expect(text, slot, start, onHash < 0 ? e : onHash, current, option));
                foreach (var hs in handlerSpans)
                {
                    var (hStart, hEnd) = text.Range(hs);
                    int brace = Scanner.Find(text.Text, hStart, hEnd, "{");
                    int from = brace < 0 ? -1 : Scanner.Find(text.Text, hStart, brace, "from", word: true);
                    if (from < 0) throw new RedesignException($"Slot '{slot.Id}': cannot locate `from` in the {stmt.TaskName} handler.");
                    edits.Add(Expect(text, slot, Scanner.SkipWs(text.Text, from + 4, brace), brace, current, option));
                }
                return edits;
            },
            Apply = (cur, option) =>
            {
                var roles = stmt.RolesExpr is SetLiteralExpr ? new SetLiteralExpr([new IdentExpr(option)]) : (Expr)new IdentExpr(option);
                var next = ReplaceStmt(cur, ai, hi, stmt, stmt with { RolesExpr = roles });
                var a = next.Actors[ai];
                var handlers = a.Handlers.ToList();
                foreach (var (_, idx) in responders) handlers[idx] = handlers[idx] with { AllowedSources = [option] };
                var acts = next.Actors.ToList();
                acts[ai] = a with { Handlers = handlers };
                return next with { Actors = acts };
            }
        };
    }

    private static ResolvedSlot ResolveEscalation(OrgSpec spec, SourceText text, RedesignSlot slot)
    {
        var (ai, hi, stmt) = FindStmt<EscalateStmt>(spec, slot, _ => true, "escalate");
        var actor = spec.Actors[ai];
        var current = stmt.RoleName;
        var options = ValidateRoles(spec, slot, current);
        var span = RootSpan(stmt, slot);
        return new ResolvedSlot
        {
            Slot = slot,
            Site = $"{actor.Name}.on {slot.Handler}: escalate",
            SiteKey = $"stmt:{span.Line}:{span.Column}",
            Line = span.Line,
            Current = current,
            Options = options,
            Edits = option =>
            {
                var (s, e) = text.Range(span);
                int kw = Scanner.Find(text.Text, s, e, "escalate", word: true);
                if (kw != s) throw new RedesignException($"Slot '{slot.Id}': cannot locate `escalate`.");
                int start = Scanner.SkipWs(text.Text, kw + "escalate".Length, e);
                return [Expect(text, slot, start, Math.Min(e, start + current.Length), current, option)];
            },
            Apply = (cur, option) => ReplaceStmt(cur, ai, hi, stmt, stmt with { RoleName = option })
        };
    }

    private static List<string> ValidateRoles(OrgSpec spec, RedesignSlot slot, string current)
    {
        var options = new List<string>();
        foreach (var alt in slot.Alternatives)
        {
            if (spec.Roles.All(r => r.Name != alt))
                throw new RedesignException($"Slot '{slot.Id}': '{alt}' is not a declared role.");
            if (alt != current && !options.Contains(alt)) options.Add(alt);
        }
        return options;
    }

    private static TextEdit Expect(SourceText text, RedesignSlot slot, int start, int end, string current, string option)
    {
        int trimmedEnd = end;
        while (trimmedEnd > start && char.IsWhiteSpace(text.Text[trimmedEnd - 1])) trimmedEnd--;
        var original = text.Text[start..trimmedEnd];
        if (original != current)
            throw new RedesignException($"Slot '{slot.Id}': expected `{current}` at line {text.LineOf(start)}, found `{original}`.");
        return new TextEdit(start, trimmedEnd - start, option);
    }

    private static (int ActorIndex, int HandlerIndex, T Stmt) FindStmt<T>(OrgSpec spec, RedesignSlot slot, Func<T, bool> match, string what)
        where T : ActorStmt
    {
        int ai = IndexOf(spec.Actors, a => a.Name == slot.Actor, $"Slot '{slot.Id}': actor '{slot.Actor}' not found.");
        var actor = spec.Actors[ai];
        var handlers = actor.Handlers.Select((h, i) => (h, i)).Where(x => x.h.HandlerKind == "message" && x.h.MsgType == slot.Handler).ToList();
        if (handlers.Count != 1)
            throw new RedesignException($"Slot '{slot.Id}': expected exactly one `on {slot.Handler}` handler in {actor.Name}, found {handlers.Count}.");
        var (handler, hi) = handlers[0];
        var found = Flatten(handler.Body).OfType<T>().Where(match).ToList();
        if (found.Count == 0) throw new RedesignException($"Slot '{slot.Id}': no `{what}` in {actor.Name}.on {slot.Handler}.");
        if (slot.Occurrence is null && found.Count > 1)
            throw new RedesignException($"Slot '{slot.Id}': {found.Count} `{what}` statements in {actor.Name}.on {slot.Handler}; set `occurrence`.");
        int oi = (slot.Occurrence ?? 1) - 1;
        if (oi >= found.Count)
            throw new RedesignException($"Slot '{slot.Id}': only {found.Count} `{what}` statement(s) in {actor.Name}.on {slot.Handler}.");
        return (ai, hi, found[oi]);
    }

    private static IEnumerable<ActorStmt> Flatten(IReadOnlyList<ActorStmt> body)
    {
        foreach (var st in body)
        {
            yield return st;
            if (st is IfStmt i)
            {
                foreach (var x in Flatten(i.ThenBranch)) yield return x;
                foreach (var x in Flatten(i.ElseBranch)) yield return x;
            }
        }
    }

    private static OrgSpec ReplaceStmt(OrgSpec spec, int ai, int hi, ActorStmt target, ActorStmt replacement)
    {
        var actor = spec.Actors[ai];
        var handler = actor.Handlers[hi];
        bool found = false;
        var body = Replace(handler.Body, target, replacement, ref found);
        if (!found) throw new RedesignException("Internal error: redesign site vanished while applying changes.");
        var handlers = actor.Handlers.ToList();
        handlers[hi] = handler with { Body = body };
        var actors = spec.Actors.ToList();
        actors[ai] = actor with { Handlers = handlers };
        return spec with { Actors = actors };
    }

    private static IReadOnlyList<ActorStmt> Replace(IReadOnlyList<ActorStmt> body, ActorStmt target, ActorStmt replacement, ref bool found)
    {
        var copy = body.ToList();
        for (int i = 0; i < copy.Count; i++)
        {
            if (ReferenceEquals(copy[i], target))
            {
                copy[i] = replacement;
                found = true;
            }
            else if (copy[i] is IfStmt ifs)
            {
                bool inner = false;
                var thenB = Replace(ifs.ThenBranch, target, replacement, ref inner);
                var elseB = Replace(ifs.ElseBranch, target, replacement, ref inner);
                if (inner)
                {
                    copy[i] = ifs with { ThenBranch = thenB, ElseBranch = elseB };
                    found = true;
                }
            }
        }
        return copy;
    }

    private static SourceSpan RootSpan(object node, RedesignSlot slot)
    {
        var span = AorgSourceMap.Get(node) ?? throw new RedesignException($"Slot '{slot.Id}': site has no source location.");
        if (span.File is not null)
            throw new RedesignException($"Slot '{slot.Id}': site is in imported file {span.File}; redesign edits only the root spec.");
        return span;
    }

    private static bool ContainsTunable(Expr e)
    {
        bool found = false;
        AorgSyntax.Walk(e, x => found |= x is TunableExpr);
        return found;
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, Func<T, bool> match, string error)
    {
        var hits = list.Select((x, i) => (x, i)).Where(t => match(t.x)).ToList();
        return hits.Count == 1 ? hits[0].i : throw new RedesignException(error);
    }

    private sealed class SourceText
    {
        private readonly List<int> _lineStarts = [0];
        public string Text { get; }

        public SourceText(string text)
        {
            Text = text;
            for (int i = 0; i < text.Length; i++)
                if (text[i] == '\n') _lineStarts.Add(i + 1);
        }

        public int Offset(int line, int col)
        {
            if (line < 1 || line > _lineStarts.Count) throw new RedesignException($"Source location line {line} is out of range.");
            return Math.Min(Text.Length, _lineStarts[line - 1] + col - 1);
        }

        public (int Start, int End) Range(SourceSpan span) => (Offset(span.Line, span.Column), Offset(span.EndLine, span.EndColumn));

        public int LineOf(int offset)
        {
            int idx = _lineStarts.BinarySearch(offset);
            return idx >= 0 ? idx + 1 : ~idx;
        }
    }

    /// <summary>Finds top-level tokens, skipping string literals, `//` comments and bracketed sub-expressions.</summary>
    private static class Scanner
    {
        public static int Find(string text, int start, int end, string token, bool last = false, bool word = false)
        {
            int depth = 0, hit = -1;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == '"')
                {
                    for (i++; i < end && text[i] != '"'; i++) if (text[i] == '\\') i++;
                    continue;
                }
                if (c == '/' && i + 1 < end && text[i + 1] == '/')
                {
                    while (i < end && text[i] != '\n') i++;
                    continue;
                }
                if (depth == 0 && string.CompareOrdinal(text, i, token, 0, token.Length) == 0 && i + token.Length <= end
                    && (!word || (IsBoundary(text, i - 1) && IsBoundary(text, i + token.Length))))
                {
                    hit = i;
                    if (!last) return hit;
                }
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
            }
            return hit;
        }

        public static int SkipWs(string text, int i, int end)
        {
            while (i < end && char.IsWhiteSpace(text[i])) i++;
            return i;
        }

        private static bool IsBoundary(string text, int i) => i < 0 || i >= text.Length || !(char.IsLetterOrDigit(text[i]) || text[i] == '_');
    }
}
