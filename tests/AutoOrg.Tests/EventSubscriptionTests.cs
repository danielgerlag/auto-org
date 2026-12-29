using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>What counts as new, and what is remembered. The whole path is tested in tests/desktop/events.test.mjs.</summary>
public class EventSubscriptionTests
{
    private const string Listed = """
        [events.new_item]
        url = "https://service.example/mcp"
        tool = "list"
        items = "found"
        id = "key"
        message = "Noticed"
        sender = "Source"
        map.item_id = "key"
        map.title = "about.name"
        """;

    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonObject Schema = (JsonObject)JsonNode.Parse("""
        { "properties": { "item_id": { "type": "string" }, "title": { "type": "string" }, "text": { "type": "string" }, "previous": { "type": "string" } }, "required": ["item_id"] }
        """)!;

    private static EventBindingEntry Entry(string toml = Listed) => OrgBindingsLoader.Parse(toml).Events.Values.Single();
    private static EventState Fresh(EventBindingEntry entry) => new("one", EventState.SourceOf(entry));
    private static SourceResult Items(params string[] keys)
        => new(new JsonObject { ["found"] = new JsonArray(keys.Select(k => (JsonNode)new JsonObject { ["key"] = k, ["about"] = new JsonObject { ["name"] = $"About {k}" } }).ToArray()) }, "");

    /// <summary>One whole check, with an inbox that takes everything unless told otherwise.</summary>
    private static async Task<(EventState State, List<string> Sent)> CheckAsync(EventBindingEntry entry, EventState state, SourceResult result, DateTimeOffset now, Func<string, JsonObject?>? answer = null)
    {
        var sent = new List<string>();
        var (next, found) = EventState.Compare(entry, state, result, Schema, now);
        next = next with { Recent = next.Recent.Where(t => t > now.AddHours(-1)).ToList() };
        next = await EventListener.SendAsync(entry, next, found, result, now, message =>
        {
            var what = message.ContainsKey("item_id") ? message["item_id"]!.GetValue<string>() : message["text"]!.GetValue<string>();
            var reply = answer?.Invoke(what) ?? new JsonObject { ["status"] = "pending", ["receipt_id"] = "r" };
            if (reply["receipt_id"] is not null) sent.Add(what);
            return Task.FromResult<JsonObject?>(reply);
        });
        return (next, sent);
    }

    [Fact]
    public async Task An_item_that_stays_listed_for_weeks_is_sent_once()
    {
        var entry = Entry();
        var (state, _) = await CheckAsync(entry, Fresh(entry), Items("old"), Start);
        (state, var sent) = await CheckAsync(entry, state, Items("old", "new"), Start.AddMinutes(5));
        Assert.Equal(["new"], sent);
        // The inbox forgets repeats after a day.
        foreach (var days in new[] { 2, 20, 45, 70 })
        {
            (state, sent) = await CheckAsync(entry, state, Items("old", "new"), Start.AddDays(days));
            Assert.Empty(sent);
        }
        (state, _) = await CheckAsync(entry, state, Items("new"), Start.AddDays(75));
        (state, sent) = await CheckAsync(entry, state, Items("new"), Start.AddDays(105));
        Assert.Empty(sent);
        Assert.Single(state.Seen);
    }

    [Fact]
    public async Task After_a_long_time_without_checks_what_stayed_listed_is_still_known()
    {
        var entry = Entry();
        var (state, _) = await CheckAsync(entry, Fresh(entry), Items("a", "b", "gone"), Start);
        (state, var sent) = await CheckAsync(entry, state, Items("a", "b", "c"), Start.AddDays(200));
        Assert.Equal(["c"], sent);
        Assert.Equal(3, state.Seen.Count);
    }

    [Fact]
    public async Task When_there_is_too_much_to_remember_the_oldest_that_is_gone_is_forgotten()
    {
        var entry = Entry();
        var (state, _) = await CheckAsync(entry, Fresh(entry), Items([.. Enumerable.Range(0, EventState.MaxSeen).Select(i => $"i{i}")]), Start);
        (state, var sent) = await CheckAsync(entry, state, Items("i0", "new"), Start.AddDays(1));
        Assert.Equal(["new"], sent);
        Assert.Equal(EventState.MaxSeen, state.Seen.Count);
        (_, sent) = await CheckAsync(entry, state, Items("i0", "new", "i2"), Start.AddDays(1));
        Assert.Empty(sent);
        Assert.Contains("in the list", Assert.Throws<InvalidOperationException>(() => EventState.Compare(entry, state, Items([.. Enumerable.Range(0, EventState.MaxSeen + 1).Select(i => $"i{i}")]), Schema, Start)).Message);
    }

    [Fact]
    public void Pausing_during_a_check_doesn_t_hide_that_the_limit_was_reached()
    {
        var kept = Fresh(Entry()) with { LeasedTo = "me", StoppedBy = EventState.Paused, StoppedAt = Start, Generation = 8 };
        var limited = kept with { StoppedBy = EventState.OverLimit, StoppedAt = Start.AddMinutes(1), Generation = 7 };
        Assert.Equal((EventState.OverLimit, Start.AddMinutes(1), null, 8), (limited.Over(kept).StoppedBy, limited.Over(kept).StoppedAt, limited.Over(kept).LeasedTo, limited.Over(kept).Generation));
        Assert.Equal(EventState.Paused, (limited with { StoppedBy = null, StoppedAt = null }).Over(kept).StoppedBy);
    }

    [Fact]
    public async Task What_arrives_from_another_host_can_t_keep_it_from_listening()
    {
        var entry = Entry();
        var (known, _) = await CheckAsync(entry, Fresh(entry), Items("a"), Start);
        var never = DateTimeOffset.MaxValue;
        var odd = known with { NextAt = never, LeasedTo = "x", LeasedUntil = never, Failures = 60, Recent = [never], Seen = new() { [known.Seen.Keys.Single()] = int.MaxValue } };
        Assert.True(odd.IsWhole);
        var record = new OrgDeploymentRecord("org", 3, "active", "Org", "1", "", "", "", "", null, Start) { Incarnation = "here" };
        var state = odd.ArrivedIn(record, Start);
        Assert.Equal(("here", 3, null, null, null, 0), (state.Incarnation, state.Generation, state.NextAt, state.LeasedTo, state.LeasedUntil, state.Failures));
        Assert.Empty(state.Recent);
        (_, var sent) = await CheckAsync(entry, state, Items("a", "b"), Start.AddMinutes(5));
        Assert.Equal(["b"], sent);
        Assert.False((known with { Skipped = [null!] }).IsWhole);
        Assert.False((known with { StoppedBy = "something else" }).IsWhole);
    }

    [Fact]
    public async Task What_a_full_inbox_refuses_is_still_new_at_the_next_check()
    {
        var entry = Entry();
        var (state, _) = await CheckAsync(entry, Fresh(entry), Items(), Start);
        var full = false;
        JsonObject? Answer(string id) => full || id == "b" && (full = true) ? new JsonObject { ["status"] = "rejected", ["code"] = "lane_full" } : null;
        (state, var sent) = await CheckAsync(entry, state, Items("a", "b", "c"), Start.AddMinutes(5), Answer);
        Assert.Equal(["a"], sent);
        Assert.True(state.NextAt < Start.AddMinutes(6), "it doesn't wait for the next interval");
        Assert.Empty(state.Skipped);
        (state, sent) = await CheckAsync(entry, state, Items("a", "b", "c"), Start.AddMinutes(6));
        Assert.Equal(["b", "c"], sent);
        Assert.Equal(3, state.Delivered);
    }

    [Fact]
    public async Task The_limit_counts_one_hour_and_stops_before_the_message_that_passes_it()
    {
        var entry = Entry(Listed + "\nmax_per_hour = 2");
        var (state, _) = await CheckAsync(entry, Fresh(entry), Items(), Start);
        (state, _) = await CheckAsync(entry, state, Items("a", "b"), Start.AddMinutes(1));
        Assert.Null(state.StoppedBy);
        (state, var sent) = await CheckAsync(entry, state, Items("a", "b", "c", "d"), Start.AddMinutes(62));
        Assert.Equal(["c", "d"], sent);
        (state, sent) = await CheckAsync(entry, state, Items("a", "b", "c", "d", "e"), Start.AddMinutes(63));
        Assert.Empty(sent);
        Assert.Equal(EventState.OverLimit, state.StoppedBy);
        (_, sent) = await CheckAsync(entry, state with { StoppedBy = null, Recent = [] }, Items("a", "b", "c", "d", "e"), Start.AddMinutes(64));
        Assert.Equal(["e"], sent);
    }

    [Fact]
    public async Task A_message_the_inbox_refuses_for_good_is_skipped_once_and_a_changed_repeat_counts_as_sent()
    {
        var entry = Entry();
        var (state, _) = await CheckAsync(entry, Fresh(entry), Items(), Start);
        JsonObject Answer(string id) => id == "bad" ? new() { ["status"] = "rejected", ["code"] = "invalid_arguments", ["error"] = "title is too long" }
            : new() { ["status"] = "rejected", ["code"] = "idempotency_conflict" };
        (state, _) = await CheckAsync(entry, state, Items("bad", "known"), Start.AddMinutes(5), Answer);
        Assert.Equal("Noticed was refused: title is too long", Assert.Single(state.Skipped).Reason);
        (_, var sent) = await CheckAsync(entry, state, Items("bad", "known"), Start.AddMinutes(10));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Text_that_changes_back_is_a_change_and_a_repeated_check_has_the_same_key()
    {
        var entry = Entry("""
            [events.page]
            url = "https://service.example/mcp"
            tool = "read"
            message = "Changed"
            sender = "Source"
            map.text = "$result"
            map.previous = "$previous"
            """);
        var (state, sent) = await CheckAsync(entry, Fresh(entry), new(null, "A"), Start);
        Assert.Empty(sent);
        var keys = new HashSet<string>();
        foreach (var text in new[] { "B", "A", "B" })
        {
            var once = EventState.Compare(entry, state, new(null, text), new JsonObject { ["properties"] = Schema["properties"]!.DeepClone() }, Start).New.Single();
            var again = EventState.Compare(entry, state, new(null, text), new JsonObject { ["properties"] = Schema["properties"]!.DeepClone() }, Start).New.Single();
            Assert.Equal(once.Key, again.Key);
            Assert.True(keys.Add(once.Key));
            state = state.After(once, entry, new(null, text), Start);
        }
    }

    [Fact]
    public void Values_are_found_by_path_and_fitted_to_the_field()
    {
        var item = JsonNode.Parse("""{ "a": { "b": [ { "c": "deep" } ] }, "n": 12345678901, "yes": true, "o": { "k": [1] } }""");
        Assert.Equal("deep", EventMapper.Text(EventMapper.At(item, "a.b[0].c")));
        Assert.Null(EventMapper.At(item, "a.b[1].c"));
        Assert.Null(EventMapper.At(item, "n.c"));
        var schema = (JsonObject)JsonNode.Parse("""
            { "properties": { "s": { "type": "string" }, "maybe": { "type": ["string", "null"] }, "n": { "type": "integer" }, "json": { "type": "string" }, "whole": { "type": "string" } }, "required": ["s"] }
            """)!;
        var (payload, problem) = EventMapper.Map(Entry() with { Map = new Dictionary<string, string> { ["s"] = "n", ["maybe"] = "yes", ["n"] = "n", ["json"] = "o", ["whole"] = "$item" } }, schema, item);
        Assert.Null(problem);
        Assert.Equal("""{"s":"12345678901","maybe":"true","n":12345678901,"json":"{\u0022k\u0022:[1]}"}""".Replace("\\u0022", "\\\""), JsonNode.Parse(payload!.ToJsonString())!.AsObject().Where(p => p.Key != "whole")
            .Aggregate(new JsonObject(), (o, p) => { o[p.Key] = p.Value!.DeepClone(); return o; }).ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Contains("\"deep\"", payload["whole"]!.GetValue<string>());
        Assert.Equal("It has no 'missing', which Noticed needs for s.", EventMapper.Map(Entry() with { Map = new Dictionary<string, string> { ["s"] = "missing" } }, schema, item).Problem);
    }

    [Fact]
    public void A_list_is_found_without_a_path_only_when_there_is_no_choice()
    {
        Assert.Equal(2, EventMapper.List(JsonNode.Parse("[1, 2]"), null).Count);
        Assert.Single(EventMapper.List(JsonNode.Parse("""{ "more": false, "x": [1] }"""), null));
        Assert.Contains("Choose one with 'items': x, y", Assert.Throws<InvalidOperationException>(() => EventMapper.List(JsonNode.Parse("""{ "x": [], "y": [] }"""), null)).Message);
        Assert.Contains("returned text, not a list", Assert.Throws<InvalidOperationException>(() => EventMapper.List(null, null)).Message);
        Assert.Contains("no list at 'x.y'", Assert.Throws<InvalidOperationException>(() => EventMapper.List(JsonNode.Parse("{}"), "x.y")).Message);
    }

    [Fact]
    public void A_shape_shows_no_value_not_even_one_used_as_a_name()
    {
        var shape = EventMapper.Shape(JsonNode.Parse("""{ "list": [ { "id": "secret-1" }, { "id": "secret-2", "extra": 5 } ], "by": { "ana@example.com": 1 }, "ids": { "1234": "x" }, "none": null, "empty": [] }""")).ToJsonString();
        Assert.Equal("""{"list":[{"id":"text","extra":"number"}],"by":{"*":"number"},"ids":{"*":"text"},"none":"nothing","empty":["nothing"]}""", shape);
        // Names that could be fields, but hold the same thing over and over, or a long number.
        Assert.Equal("""{"people":{"*":{"age":"number"}},"plans":{"*":"text"},"from":{"to":{"age":"number"},"by":{"age":"number"}}}""", EventMapper.Shape(JsonNode.Parse(
            """{ "people": { "ana": { "age": 1 }, "ben": { "age": 2 }, "cy": { "age": 3 } }, "plans": { "layoffs-2026": "x" }, "from": { "to": { "age": 1 }, "by": { "age": 2 } } }""")).ToJsonString());
    }

    [Fact]
    public void What_was_seen_is_only_kept_while_the_same_thing_is_listened_to()
    {
        var entry = Entry();
        Assert.Equal(EventState.SourceOf(entry), EventState.SourceOf(Entry(Listed + "\nevery = \"1h\"\nmax_per_hour = 3")));
        Assert.NotEqual(EventState.SourceOf(entry), EventState.SourceOf(Entry(Listed + "\nwith.state = \"open\"")));
        Assert.NotEqual(EventState.SourceOf(entry), EventState.SourceOf(Entry(Listed.Replace("service.example", "other.example"))));
    }

    [Theory]
    [InlineData("with.a = [\"x\", 2026-01-01]", "'with.a' must be text in quotes")]
    [InlineData("with.a = [\"x\"", "'with.a' must be text in quotes")]
    [InlineData("with.a = \"x\" \"y\"", "'with.a' must be text in quotes")]
    [InlineData("with.a = { b = 1, b = 2 }", "'with.a' must be text in quotes")]
    [InlineData("with.a = { \"b\": 1 }", "or an object such as { key = \"value\" }")]
    [InlineData("with.a = 2026-01-01", "'with.a' must be text in quotes")]
    [InlineData("every = \"8d\"", "'every' must be a time")]
    [InlineData("max_per_hour = 0", "from 1 to 1000")]
    [InlineData("header.x = \"1\"\nenv.y = \"2\"", "belong to a 'command'")]
    [InlineData("resource = \"a://b\"", "either 'tool', 'resource' or 'event'")]
    public void Mistakes_are_named(string line, string problem)
        => Assert.Contains(problem, Assert.Throws<OrgBindingsValidationException>(() => Entry(Listed + "\n" + line)).Message);

    private static ConnectedEvent Told(string input, string payload = "{}")
        => new("thing.happened", null, "", ["push"], JsonSerializer.Deserialize<JsonElement>(input), JsonSerializer.Deserialize<JsonElement>(payload));

    private static string? HeadersOf(string input, string arguments = "{}", string name = "thing.happened")
        => McpEvents.Headers(Told(input) with { Name = name }, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)!) is { } headers ? string.Join("; ", headers.Select(h => $"{h.Key}: {h.Value}")) : null;

    [Fact]
    public void An_event_s_name_and_marked_arguments_go_into_headers_as_the_protocol_says()
    {
        const string marked = """{ "properties": { "region": { "type": "string", "x-mcp-header": "Region" }, "in": { "type": "object", "properties": { "n": { "type": "integer", "x-mcp-header": "N" } } }, "free": { "type": "string" } } }""";
        Assert.Equal("Mcp-Name: thing.happened; Mcp-Param-Region: us-west1; Mcp-Param-N: 42", HeadersOf(marked, """{ "region": "us-west1", "in": { "n": 42 }, "free": "x" }"""));
        Assert.Equal("Mcp-Name: thing.happened", HeadersOf(marked));
        // The specification's own examples.
        foreach (var (value, encoded) in new[] { ("Hello, 世界", "=?base64?SGVsbG8sIOS4lueVjA==?="), (" padded ", "=?base64?IHBhZGRlZCA=?="), ("line1\nline2", "=?base64?bGluZTEKbGluZTI=?="), ("=?base64?literal?=", "=?base64?PT9iYXNlNjQ/bGl0ZXJhbD89?=") })
            Assert.Equal($"Mcp-Name: thing.happened; Mcp-Param-Region: {encoded}", HeadersOf(marked, JsonSerializer.Serialize(new { region = value })));
        Assert.Equal("Mcp-Name: =?base64?w6k=?=", HeadersOf("{}", name: "é"));
    }

    [Theory]
    [InlineData("""{ "properties": { "a": { "type": "string", "x-mcp-header": "" } } }""")]
    [InlineData("""{ "properties": { "a": { "type": "string", "x-mcp-header": "a b" } } }""")]
    [InlineData("""{ "properties": { "a": { "type": "string", "x-mcp-header": "A\r\nX" } } }""")]
    [InlineData("""{ "properties": { "a": { "type": "number", "x-mcp-header": "A" } } }""")]
    [InlineData("""{ "properties": { "a": { "type": "string", "x-mcp-header": "A" }, "b": { "type": "string", "x-mcp-header": "a" } } }""")]
    [InlineData("""{ "anyOf": [ { "properties": { "a": { "type": "string", "x-mcp-header": "A" } } } ] }""")]
    public void An_event_with_wrong_rules_for_headers_is_left_out(string input) => Assert.Null(HeadersOf(input));

    [Fact]
    public void A_path_is_only_refused_when_the_event_s_schema_rules_it_out()
    {
        var closed = Told("{}", """{ "properties": { "who": { "properties": { "name": { "type": "string" } }, "additionalProperties": false }, "tags": { "items": { "properties": { "t": {} }, "additionalProperties": false } }, "loose": { "properties": { "l": {} } }, "open": { "properties": {}, "additionalProperties": true }, "ref": { "$ref": "#/x" } } }""");
        foreach (var path in new[] { "eventId", "timestamp", "data", "$item", "data.who.name", "data.tags[0].t", "data.open.anything", "data.ref.anything" }) Assert.Null(McpEvents.Missing(closed, path));
        Assert.Contains("has no 'data.who.age'. It has: name", McpEvents.Missing(closed, "data.who.age")!.Value.Problem);
        Assert.Contains("has no 'data.tags[0].x'. It has: t", McpEvents.Missing(closed, "data.tags[0].x")!.Value.Problem);
        Assert.Contains("Paths start with data.", McpEvents.Missing(closed, "who.name")!.Value.Problem);
        Assert.Equal((true, true, false), (McpEvents.Missing(closed, "data.who.age")!.Value.Never, McpEvents.Missing(closed, "who.name")!.Value.Never, McpEvents.Missing(closed, "data.loose.x")!.Value.Never));
        Assert.Null(McpEvents.Missing(Told("{}"), "data.anything"));
    }

    [Fact]
    public void The_schema_of_an_output_with_files_stands_by_itself()
    {
        var spec = AorgParser.Parse("""
            org Files version "1"
              msg Send(id: Id, doc: File, more: List<File>, maybe: File?)
              msg Sent(id: Id, doc: File, more: List<File>, maybe: File?)
              actor Desk[id: Id] {
                on m: Send from External { emit Sent(m.id, m.doc, m.more, m.maybe) -> External }
              }
            """);
        var (_, schema) = Assert.Single(OutputFeed.Of(spec));
        Assert.DoesNotContain("$ref", schema.ToJsonString());
        var file = new OrgFile("f1", "00", "text/plain", 5).ToDictionary();
        foreach (var part in new[] { schema["properties"]!["doc"], schema["properties"]!["more"]!["items"], schema["properties"]!["maybe"]!["oneOf"]![0] })
            Assert.Equal(file.Keys.Order(), part!["properties"]!.AsObject().Select(p => p.Key).Order());
        Assert.Equal("null", schema["properties"]!["maybe"]!["oneOf"]![1]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void An_event_is_heard_once_and_needs_an_id()
    {
        var entry = OrgBindingsLoader.Parse("[events.told]\nurl = \"https://service.example/mcp\"\nevent = \"x\"\nmessage = \"Noticed\"\nsender = \"Source\"\nmap.item_id = \"data.key\"\nignore.data.by = \"me\"\n").Events.Values.Single();
        static JsonObject Of(string json) => (JsonObject)JsonNode.Parse(json)!;
        var state = Fresh(entry);
        var found = state.Hear(entry, Of("""{ "eventId": "1", "data": { "key": "a" } }"""), Schema);
        Assert.False(state.IsToIgnore(entry, Of("""{ "eventId": "1", "data": { "key": "a" } }""")));
        Assert.Equal("a", found.Payload!["item_id"]!.GetValue<string>());
        state = state.After(found, entry, new(null, ""), Start);
        Assert.True(state.IsToIgnore(entry, Of("""{ "eventId": "1", "data": { "key": "other" } }""")));
        Assert.True(state.IsToIgnore(entry, Of("""{ "eventId": "2", "data": { "key": "b", "by": "me" } }""")));
        Assert.Contains("no eventId", state.Hear(entry, Of("""{ "data": { "key": "b" } }"""), Schema).Skip);
        for (var i = 0; i < EventState.MaxHeard + 5; i++) state = state.After(new($"k{i}", null), entry, new(null, ""), Start);
        Assert.Equal(EventState.MaxHeard, state.Heard.Count);
        Assert.NotEqual(EventState.SourceOf(entry), EventState.SourceOf(entry with { Event = "y" }));
    }

    [Fact]
    public void A_change_that_is_told_during_a_check_brings_the_next_one_forward()
    {
        var kept = Fresh(Entry()) with { Woken = true, WatchedBy = "other", WatchedUntil = Start };
        var next = kept with { NextAt = Start.AddHours(1), Woken = false, WatchedBy = null };
        Assert.Equal((null, false, "other"), (next.Over(kept).NextAt, next.Over(kept).Woken, next.Over(kept).WatchedBy));
        Assert.Equal(Start.AddHours(1), next.Over(kept with { Woken = false }).NextAt);
    }

    [Theory]
    [InlineData(true, "\n\n", false)]
    [InlineData(true, "\r\n\r\n", false)]
    [InlineData(true, "\r\r", false)]
    [InlineData(true, "\n\r\n", false)]
    [InlineData(true, "\r\n", true)]
    [InlineData(true, "\r", true)]
    [InlineData(true, "\n", true)]
    [InlineData(false, "\n\n", true)]
    public async Task A_lasting_answer_is_limited_by_message_and_any_other_as_a_whole(bool lasting, string between, bool refused)
    {
        var part = System.Text.Encoding.ASCII.GetBytes(new string('x', 100_000) + between);
        await using var stream = new OutboundHttp.Counted(lasting, new(), new MemoryStream(Enumerable.Repeat(part, 120).SelectMany(p => p).ToArray()));
        // Also when a line's end is split between two reads.
        var read = await Record.ExceptionAsync(() => stream.CopyToAsync(Stream.Null, 1 + between.Length));
        Assert.Equal(refused, read is HttpRequestException);
    }

    [Fact]
    public async Task A_lasting_answer_can_t_send_without_end_and_says_which_limit_it_broke()
    {
        async Task<string?> ReasonAsync(byte[] sent, int atOnce = 81_920)
        {
            var broken = new OutboundHttp.BrokenLimit();
            await using var stream = new OutboundHttp.Counted(true, broken, new MemoryStream(sent));
            await Record.ExceptionAsync(() => stream.CopyToAsync(Stream.Null, atOnce));
            return broken.Reason;
        }
        Assert.Contains("too much at once", await ReasonAsync(System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(":\n\n", 5_001)))));
        Assert.Contains("more than 256 KB", await ReasonAsync(new byte[300_000]));
        var large = System.Text.Encoding.ASCII.GetBytes($"data: a\n\ndata: {new string('x', 300_000)}\n\ndata: b\n\n");
        foreach (var atOnce in new[] { 1_000, 262_144, 1_000_000 }) Assert.Contains("more than 256 KB", await ReasonAsync(large, atOnce));
        Assert.Null(await ReasonAsync(System.Text.Encoding.ASCII.GetBytes("data: x\n\n")));
    }

    [Fact]
    public void A_program_with_a_Windows_path_is_the_one_that_was_connected()
    {
        const string written = "command = \"C:\\\\my tools\\\\new.exe\"";
        var target = new ToolTarget("Program", Command: @"C:\my tools\new.exe");
        var connection = new ToolConnection(target, ToolConnection.Connected, false, null, Start);
        var listens = OrgBindingsLoader.Parse(Listed.Replace("url = \"https://service.example/mcp\"", written));
        Assert.Equal(target.Command, listens.Events.Values.Single().Source.Command);
        Assert.True(ToolConnections.IsUsedBy(connection, listens));
        Assert.True(ToolConnections.IsUsedBy(connection, OrgBindingsLoader.Parse($"[tools.Program]\nbackend = \"mcp\"\n{written}\n")));
        Assert.False(ToolConnections.IsUsedBy(connection, OrgBindingsLoader.Parse("[tools.Program]\nbackend = \"mcp\"\ncommand = \"other\"\n")));
    }

    [Fact]
    public void A_hash_in_quotes_of_either_kind_isn_t_a_comment()
    {
        var entry = Entry(Listed + """

            with.query = 'label:#urgent' # not this
            with.deep = { a = ['#1', "it's #2"], b = "#3" } # it's a comment
            ignore.by = "C:\\dir # x"
            """);
        Assert.Equal("""{"query":"label:#urgent","deep":{"a":["#1","it\u0027s #2"],"b":"#3"}}""", JsonSerializer.Serialize(entry.Arguments));
        Assert.Equal("C:\\dir # x", entry.Ignore.Values.Single());
    }

    [Fact]
    public void Names_that_differ_only_in_capitals_are_refused()
        => Assert.Contains("differ only in capitals", Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse(Listed + "\n" + Listed.Replace("new_item", "New_Item"))).Message);

    [Fact]
    public async Task A_server_s_own_bindings_can_t_listen()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, Listed);
            var refused = await Assert.ThrowsAnyAsync<NotSupportedException>(() => ControlPlaneHostBuilder.BuildAsync(new AutoOrgServerOptions { Mode = "api", BindingsPath = file }));
            Assert.Contains("[events.*] belongs in the bindings of one organization", refused.Message);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Arguments_keep_their_kinds()
        => Assert.Equal("""{"a":"text","b":5,"c":true,"d":["x","y"],"e":{"type":"All","of":[{"n":-1.5,"odd key":"a = b, }"}],"none":{}}}""", JsonSerializer.Serialize(Entry(Listed
            + "\nwith.a = 'text'\nwith.b = 5\nwith.c = true\nwith.d = [\"x\", 'y',]\nwith.e = { type = \"All\", of = [ { n = -1.5, 'odd key' = 'a = b, }' } ], none = {} } # the view").Arguments));

    [Fact]
    public void A_host_that_can_t_listen_refuses_instead_of_ignoring_it()
    {
        var spec = AorgParser.Parse("org Any version \"1\"\nmsg M(id: Id)\nactor A[id: Id] {\n  state { seen = false }\n  on m: M from Outside { seen = true }\n}\n");
        var refused = Assert.Throws<OrgBindingsValidationException>(() => OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(Listed), spec, null));
        Assert.Contains("[events.new_item] works only in organizations created from an AI app", refused.Message);
    }
}
