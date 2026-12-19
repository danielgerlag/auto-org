using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Cli;

/// <summary>Format the source tokens, not the lowered AST: imports need not be resolved, and
/// comments, numeric spelling, string escapes and directive contents survive unchanged.</summary>
internal static class AorgFormatter
{
    private readonly record struct Frame(string Close, bool Block, string Section);

    public static string Format(string source)
    {
        var tokens = AorgParser.Tokenize(source);
        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        // Walk token spans in order. The lexer counts CRLF as one character, including inside
        // quoted strings; keep the original source slices rather than normalizing literal content.
        int cursor = 0, line = 1, column = 1;
        int AdvanceTo(int targetLine, int targetColumn)
        {
            while (line < targetLine)
            {
                cursor = source.IndexOf('\n', cursor) + 1;
                line++;
                column = 1;
            }
            while (column < targetColumn)
            {
                if (source[cursor] == '\r' && cursor + 1 < source.Length && source[cursor + 1] == '\n') cursor++;
                cursor++;
                column++;
            }
            return cursor;
        }

        var output = new StringBuilder(source.Length);
        var stack = new Stack<Frame>();
        int offset = 0;
        bool afterBlock = false, tight = false;
        string header = "";
        string At(int index) => index < 0 || index >= tokens.Count ? ""
            : tokens[index].Kind == "STRING" ? "\"" : tokens[index].Text;

        void Separate(int breaks, bool space, bool continuation = false)
        {
            if (output.Length == 0) return;
            if (breaks > 0)
            {
                output.Append(newline);
                if (breaks > 1) output.Append(newline);
                output.Append(' ', (stack.Count + (continuation ? 1 : 0)) * 2);
            }
            else if (space) output.Append(' ');
        }

        for (int i = 0; i <= tokens.Count; i++)
        {
            int start = i == tokens.Count ? source.Length : AdvanceTo(tokens[i].Line, tokens[i].Col);
            var gap = source.AsSpan(offset, start - offset);
            int breaks = 0;
            foreach (var range in gap.Split('\n'))
            {
                if (range.Start.Value != 0) breaks++;
                var comment = gap[range].TrimStart().TrimEnd('\r');
                if (comment.IsEmpty) continue;
                if (!comment.StartsWith("//")) throw new FormatException("Cannot determine source token boundaries.");
                Separate(breaks, true);
                output.Append(comment);
                breaks = 0;
            }
            if (i == tokens.Count) break;

            var token = tokens[i];
            string current = At(i), prev = At(i - 1), before = At(i - 2), next = At(i + 1);
            bool closesBlock = false, closesType = false;
            string closedSection = "";
            if (current is "}" or ")" or "]" || current == ">" && stack.TryPeek(out var top) && top.Close == ">")
            {
                if (!stack.TryPop(out var frame) || frame.Close != current)
                    throw new FormatException($"Line {token.Line}: Unexpected '{current}'.");
                closesBlock = frame.Block;
                closesType = current == ">";
                closedSection = frame.Section;
            }
            stack.TryPeek(out var parent);
            bool opensType = current == "<" && prev is "Set" or "Option" or "List" or "Judgment";
            bool newLine = closesBlock || afterBlock && current is not ("else" or ",")
                || prev == "{" && current != "}" && parent.Block
                || token.Kind is "IDENT" or "STRING" or "NUMBER" && StartsItem(before, prev, current, next, parent);
            bool space = !tight && !opensType && !closesType && current is not ("," or ":" or "." or ".." or "?" or ")" or "]")
                && prev is not ("(" or "[" or "." or ".." or "!" or "{")
                && current != "}"
                && !(current == "(" && i > 0 && tokens[i - 1].Kind == "IDENT" && prev is not ("if" or "require" or "stash_until" or "implies" or "in" or "match" or "whenever" or "eventually" or "when"))
                && !(current == "[" && before is "actor" or "agent")
                && !(current is "ms" or "s" or "m" or "h" or "d" && i > 0 && tokens[i - 1].Kind == "NUMBER");
            bool continuation = !newLine && (prev is ":" or "implies" or "&&" or "||" or "=>" ||
                current is "decreases" or "on_hash" or "implies" or "&&" or "||" ||
                current == "for" && parent.Section != "verify");
            Separate(newLine ? Math.Max(1, breaks) : breaks, space, continuation);
            offset = AdvanceTo(token.EndLine, token.EndCol);
            output.Append(source, start, offset - start);
            tight = opensType || current == "-" && prev is "(" or "{" or "," or ":" or "=" or "==" or "!=" or "<" or ">" or "<=" or ">=" or "=>";
            afterBlock = closesBlock;

            if (current == "{")
            {
                bool literal = before is "enum" or "on" || prev is ":" or "=" or "+=" or "->" or "in" or "subset_of" or "==" or "!=" or "(" or ","
                    || prev == "=>" && parent.Section is "first" or "unique" or "collect";
                string section = prev is ")" or "]" ? header :
                    before is "tool" or "group" or "agent" or "actor" or "task" or "approval" or "verify" or "for" ? before : prev;
                stack.Push(new("}", !literal && next != "}", section));
            }
            else if (current is "(" or "[" || opensType)
                stack.Push(new(current == "(" ? ")" : current == "[" ? "]" : ">", false, before));
            header = closedSection;
        }
        if (stack.TryPeek(out var unclosed)) throw new FormatException($"Expected '{unclosed.Close}' before end of file.");
        if (output.Length > 0) output.Append(newline);
        var result = output.ToString();
        if (!tokens.Select(t => (t.Kind, t.Text)).SequenceEqual(AorgParser.Tokenize(result).Select(t => (t.Kind, t.Text))))
            throw new FormatException("Formatting would change the token stream; file not modified.");
        return result;
    }

    private static bool StartsItem(string before, string prev, string current, string next, Frame parent)
    {
        if (prev is "" or "." or ":" or "=" or "=>" or "->" or "let" or "reentrant" or "stateless") return false;
        if (parent.Close is null)
            return current is "org" or "lib" or "import" or "enum" or "msg" or "extern" or "actor" or "agent"
                or "memory" or "group" or "skill" or "judge" or "decision" or "role" or "task" or "approval" or "policy"
                or "verify" or "world" or "domain" or "migrate" or "learn" or "budget" or "assurance" || next == "tool";
        if (!parent.Block) return false;
        return parent.Section switch
        {
            "bounds" or "group" => next == ":",
            "state" => next is ":" or "=",
            "tool" => next == "(" || current == "cost_usd",
            "first" or "unique" or "collect" => current == "else"
                || before == "=>" && prev is not ("(" or "{" or "!" or "-") && current is not ("in" or "subset_of" or "implies"),
            "verify" => current is "input" or "bounds" or "for" or "invariant" or "effect" or "temporal" or "conservation",
            "for" => current is "invariant" or "whenever",
            "task" or "approval" => current is "prompt" or "optional" or "response" or "authorizes",
            "response" => current == "optional" || next == ":" && prev != "optional",
            "agent" => current is "memory" or "tools" or "skills" or "decisions" or "receives" or "emits" or "escalates"
                || current == "\"" && prev != "model",
            _ => current is "on" or "action" or "invariant" or "at_most_once"
                or "let" or "require" or "call" or "emit" or "assign" or "match" or "cancel" or "do" or "stash_until"
                or "append" or "curate" or "escalate" || current == "state" && next == "{"
                || current is "timer" or "reminder" && prev is not ("on" or "cancel")
                || next is "=" or "+=" || next == "=>" && current != "else"
        };
    }
}
