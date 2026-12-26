using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace AutoOrg.Server;

/// <summary>How an AI app starts aorg's MCP server.</summary>
internal sealed record ServerCommand(string Command, IReadOnlyList<string> Arguments)
{
    /// <summary>Whether this starts aorg, from any location or version. An entry that doesn't belongs to someone else.</summary>
    public bool IsAorg => Arguments is [.., "mcp"]
        && new[] { Command }.Concat(Arguments).Any(p => p.Split('/', '\\')[^1] is "aorg-server" or "aorg-server.exe" or "aorg-server.dll");

    public bool SameAs(ServerCommand other) => Command == other.Command && Arguments.SequenceEqual(other.Arguments);
}

/// <summary>A settings file that is left alone, and why.</summary>
internal sealed class ConfigFileException(string message) : Exception(message);

/// <summary>
/// Adds, updates and removes one server in an app's settings, changing only the bytes that belong to it. Text in, text out:
/// the same input always gives the same output, which is what lets undo recognize an otherwise unchanged file.
/// </summary>
internal abstract class ServerEntries
{
    public const string Name = "aorg";

    /// <summary>The registered command, or null when there is none.</summary>
    public abstract ServerCommand? Find(string text);
    protected abstract string Add(string text, ServerCommand server);
    protected abstract string Update(string text, ServerCommand server);
    protected abstract string Delete(string text);

    public string Set(string text, ServerCommand server)
    {
        var existing = Find(text);
        if (existing is null) return Check(Add(text, server), server);
        if (!existing.IsAorg) throw new ConfigFileException($"it already has a different server named \"{Name}\"");
        return existing.SameAs(server) ? text : Check(Update(text, server), server);
    }

    public string Remove(string text) => Find(text) is { IsAorg: true } ? Check(Delete(text), null) : text;

    private string Check(string text, ServerCommand? expected)
    {
        try
        {
            var actual = Find(text);
            if (expected is null ? actual is null : actual?.SameAs(expected) == true) return text;
        }
        catch (ConfigFileException) { }
        throw new ConfigFileException("its layout can't be edited safely");
    }

    protected static string Apply(string text, params (int Start, int End, string Replacement)[] edits)
    {
        foreach (var (start, end, replacement) in edits.OrderByDescending(e => e.Start).ThenByDescending(e => e.End))
            text = string.Concat(text.AsSpan(0, start), replacement, text.AsSpan(end));
        return text;
    }

    protected static string LineBreak(string text) => text.Contains("\r\n") ? "\r\n" : "\n";
}

/// <summary>JSON settings with a map of servers. Comments and trailing commas are accepted and kept.</summary>
internal sealed class JsonServerEntries(string section, Func<ServerCommand, JsonObject> describe) : ServerEntries
{
    private static readonly JsonReaderOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private sealed record Member(string Name, int NameStart, int Start, int End, JsonTokenType Type);
    private sealed record Span(int Open, int Close, IReadOnlyList<Member> Members)
    {
        public Member? this[string name] => Members.Where(m => m.Name == name).ToList() switch
        {
            [] => null,
            [var one] => one,
            _ => throw new ConfigFileException($"it has \"{name}\" more than once")
        };
    }

    public override ServerCommand? Find(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Section(text, ReadRoot(text)) is not { } servers || servers[Name] is not { } entry) return null;
        if (entry.Type != JsonTokenType.StartObject) return new ServerCommand("", []);
        var fields = Read(text, entry);
        var command = fields["command"] is { Type: JsonTokenType.String } c ? JsonNode.Parse(text[c.Start..c.End])!.GetValue<string>() : "";
        var arguments = fields["args"] is { Type: JsonTokenType.StartArray } a
            ? JsonNode.Parse(text[a.Start..a.End], documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!
                .AsArray().Select(v => v is JsonValue value && value.TryGetValue<string>(out var s) ? s : "").ToList()
            : [];
        return new ServerCommand(command, arguments);
    }

    protected override string Add(string text, ServerCommand server)
    {
        if (string.IsNullOrWhiteSpace(text)) text = "{\n}\n";
        var root = ReadRoot(text);
        var unit = root.Members.Count > 0 && Indent(text, root.Members[0].NameStart) is { Length: > 0 } first ? first : "  ";
        if (Section(text, root) is { } servers) return AddMember(text, root, servers, unit, Name, describe(server));
        return AddMember(text, root, root, unit, section, new JsonObject { [Name] = describe(server) });
    }

    protected override string Update(string text, ServerCommand server)
    {
        var fields = Read(text, Section(text, ReadRoot(text))![Name]!);
        return Apply(text, (fields["command"]!.Start, fields["command"]!.End, Compact(server.Command)),
            (fields["args"]!.Start, fields["args"]!.End, Compact(server.Arguments)));
    }

    protected override string Delete(string text)
    {
        var servers = Section(text, ReadRoot(text))!;
        var index = servers.Members.TakeWhile(m => m.Name != Name).Count();
        var entry = servers.Members[index];
        var start = entry.NameStart;
        while (char.IsWhiteSpace(text[start - 1])) start--;
        var last = index == servers.Members.Count - 1;
        var after = Comma(text, entry.End, last ? servers.Close : servers.Members[index + 1].NameStart);
        // The last entry takes the comma before it, unless this file ends its lists with one.
        var comma = after ?? (index > 0 ? Comma(text, servers.Members[index - 1].End, entry.NameStart) : null);
        return comma is { } at ? Apply(text, (start, entry.End, ""), (at, at + 1, "")) : Apply(text, (start, entry.End, ""));
    }

    private Span? Section(string text, Span root) => root[section] switch
    {
        null => null,
        { Type: JsonTokenType.StartObject } found => Read(text, found),
        _ => throw new ConfigFileException($"\"{section}\" isn't a list of servers")
    };

    private static string AddMember(string text, Span root, Span parent, string unit, string name, JsonNode value)
    {
        var end = parent.Close;
        while (char.IsWhiteSpace(text[end - 1])) end--;
        var trailing = parent.Members.Count > 0 && Comma(text, parent.Members[^1].End, parent.Close) is not null;
        var comma = parent.Members.Count > 0 && !trailing ? "," : "";
        var commaAt = comma.Length > 0 ? parent.Members[^1].End : end;
        // Someone who keeps everything on one line gets one line back.
        var nested = parent.Open > root.Open;
        if (!text.AsSpan(parent.Open, parent.Close - parent.Open).Contains('\n') && (parent.Members.Count > 0 || nested && !text.Trim().Contains('\n')))
        {
            var entry = $"{(parent.Members.Count > 0 ? " " : "")}{Compact(name)}: {Compact(value)}{(trailing ? "," : "")}";
            return commaAt == end ? Apply(text, (end, end, comma + entry)) : Apply(text, (commaAt, commaAt, comma), (end, end, entry));
        }

        var newLine = LineBreak(text);
        var outer = Indent(text, parent.Open, wholeLine: true);
        var inner = parent.Members.Count > 0 && Indent(text, parent.Members[^1].NameStart) is { Length: > 0 } sibling ? sibling : outer + unit;
        var body = Indented(value, unit).ReplaceLineEndings(newLine + inner);
        var member = $"{newLine}{inner}{Compact(name)}: {body}{(trailing ? "," : "")}";
        if (!text.AsSpan(end, parent.Close - end).Contains('\n')) member += newLine + outer;
        return commaAt == end ? Apply(text, (end, end, comma + member)) : Apply(text, (commaAt, commaAt, comma), (end, end, member));
    }

    /// <summary>The white space a line starts with. Empty when something else comes before <paramref name="position"/> on it.</summary>
    private static string Indent(string text, int position, bool wholeLine = false)
    {
        var line = text.LastIndexOf('\n', Math.Max(0, position - 1)) + 1;
        var end = line;
        while (end < position && text[end] is ' ' or '\t') end++;
        return wholeLine || end == position ? text[line..end] : "";
    }

    /// <summary>The first comma between two positions that isn't inside a comment.</summary>
    private static int? Comma(string text, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            if (text[i] == ',') return i;
            if (text[i] != '/') continue;
            i = text[i + 1] == '/' ? text.IndexOfAny(['\n', '\r'], i) : text.IndexOf("*/", i + 2, StringComparison.Ordinal) + 1;
        }
        return null;
    }

    private static Span ReadRoot(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, Lenient);
        try
        {
            reader.Read();
            if (reader.TokenType != JsonTokenType.StartObject) throw new ConfigFileException("it isn't a JSON object");
            while (reader.Read()) { }
        }
        catch (JsonException ex) { throw new ConfigFileException($"it isn't valid JSON (line {ex.LineNumber + 1})"); }
        return Read(text, 0, text.Length);
    }

    private static Span Read(string text, Member member) => Read(text, member.Start, member.End);

    private static Span Read(string text, int from, int to)
    {
        var bytes = Encoding.UTF8.GetBytes(text[from..to]);
        int At(long offset) => from + Encoding.UTF8.GetCharCount(bytes, 0, (int)offset);
        var reader = new Utf8JsonReader(bytes, Lenient);
        reader.Read();
        var open = At(reader.TokenStartIndex);
        var members = new List<Member>();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var (name, nameStart) = (reader.GetString()!, At(reader.TokenStartIndex));
            reader.Read();
            var (start, type) = (At(reader.TokenStartIndex), reader.TokenType);
            reader.Skip();
            members.Add(new Member(name, nameStart, start, At(reader.BytesConsumed), type));
        }
        return new Span(open, At(reader.TokenStartIndex), members);
    }

    private static string Compact<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static string Indented(JsonNode value, string unit) => value.ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, NewLine = "\n",
        IndentCharacter = unit[0], IndentSize = Math.Min(unit.Length, 127)
    });
}

/// <summary>Codex's config.toml, which the ChatGPT desktop app shares: `[mcp_servers.aorg]`.</summary>
internal sealed class TomlServerEntries : ServerEntries
{
    private const string Section = "mcp_servers";

    public override ServerCommand? Find(string text)
    {
        var problem = Parse(text).Diagnostics.FirstOrDefault(d => d.Kind == DiagnosticMessageKind.Error);
        if (problem is not null) throw new ConfigFileException($"it isn't valid TOML (line {problem.Span.Start.Line + 1})");
        TomlTable model;
        try { model = TomlSerializer.Deserialize<TomlTable>(text)!; }
        catch (TomlException ex) { throw new ConfigFileException($"it isn't valid TOML ({ex.Message})"); }
        if (!model.TryGetValue(Section, out var servers)) return null;
        if (servers is not TomlTable table) throw new ConfigFileException($"\"{Section}\" isn't a list of servers");
        if (!table.TryGetValue(Name, out var entry)) return null;
        return entry is TomlTable fields && fields.TryGetValue("command", out var command)
            ? new ServerCommand(command as string ?? "", fields.TryGetValue("args", out var args) && args is TomlArray list ? [.. list.Select(a => a as string ?? "")] : [])
            : new ServerCommand("", []);
    }

    protected override string Add(string text, ServerCommand server)
    {
        var newLine = LineBreak(text);
        var before = text.Length == 0 ? "" : text.EndsWith('\n') ? newLine : newLine + newLine;
        return $"{text}{before}[{Section}.{Name}]{newLine}command = {Quote(server.Command)}{newLine}args = {List(server.Arguments)}{newLine}";
    }

    protected override string Update(string text, ServerCommand server)
    {
        var table = Tables(text).FirstOrDefault(t => t.Path.Count == 2).Table;
        var command = table?.Items.FirstOrDefault(i => KeyOf(i.Key!) is ["command"])?.Value;
        var arguments = table?.Items.FirstOrDefault(i => KeyOf(i.Key!) is ["args"])?.Value;
        return command is null || arguments is null ? text : Apply(text,
            (command.Span.Offset, command.Span.Offset + command.Span.Length, Quote(server.Command)),
            (arguments.Span.Offset, arguments.Span.Offset + arguments.Span.Length, List(server.Arguments)));
    }

    protected override string Delete(string text) => Apply(text, [.. Tables(text).Select(t =>
    {
        var (start, end) = (t.Table.Span.Offset, t.Table.Span.Offset + t.Table.Span.Length);
        // The blank line that set it apart goes too.
        if (start >= 2 && text[start - 1] == '\n' && text[..(start - 1)].TrimEnd(' ', '\t', '\r').EndsWith('\n'))
            start = text.LastIndexOf('\n', start - 2) + 1;
        return (start, end, "");
    })]);

    /// <summary>Our table and the ones inside it, such as `[mcp_servers.aorg.env]`.</summary>
    private static IEnumerable<(TableSyntaxBase Table, IReadOnlyList<string> Path)> Tables(string text)
        => Parse(text).Tables.Select(t => (Table: t, Path: KeyOf(t.Name!))).Where(t => t.Path is [Section, Name, ..]);

    private static IReadOnlyList<string> KeyOf(KeySyntax key)
        => [Part(key.Key!), .. key.DotKeys.Select(d => Part(d.Key!))];

    private static string Part(BareKeyOrStringValueSyntax part) => part is StringValueSyntax s ? s.Value ?? "" : ((BareKeySyntax)part).Key!.Text ?? "";

    private static DocumentSyntax Parse(string text) => SyntaxParser.Parse(text, "config.toml", validate: true);

    private static string List(IReadOnlyList<string> values) => $"[{string.Join(", ", values.Select(Quote))}]";

    /// <summary>A literal string keeps Windows paths readable, and JSON escapes some characters in a way TOML doesn't read. It can't hold a quote or a control character.</summary>
    private static string Quote(string value)
        => value.Any(c => c == '\\' || char.IsSurrogate(c)) && !value.Contains('\'') && !value.Any(char.IsControl) ? $"'{value}'"
            : JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
