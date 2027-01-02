using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>The tools that connect a model or an outside service, and the starter organizations.</summary>
internal sealed partial class DesktopTools
{
    [Description("Shows which AI model organizations here use, and gives the link where the user connects one. The user signs in or enters a key there; never ask for a key in chat.")]
    private async Task<CallToolResult> ConnectModelAsync(
        [Description("What the user wants to use: `openrouter` (sign in, one account for many models), `copilot` (a GitHub token) or `api_key` (a key for any OpenAI-compatible service), or a provider from keyForms.")] string? provider = null,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var connections = await GetAsync(http, "/desktop/connections", ct);
        var model = connections["model"] as JsonObject;
        var keyForms = connections["keyForms"] as JsonArray;
        if (provider is not null && !((provider is ModelConnections.OpenRouter or ModelConnections.ApiKey)
                && connections["offersOpenRouter"]?.GetValue<bool>() == true)
            && keyForms?.Any(item => item?["provider"]?.GetValue<string>() == provider) != true)
            return Error("unknown_provider", "Choose a provider available on the connections page.");
        var url = await PageLinkAsync(http, $"{DesktopConnections.Page}{(provider is null ? "" : $"?model={provider}")}", ct);
        var problem = Text(model, "problem");
        var text = model is null ? "No AI model is connected. Organizations run without one, except for their AI agents and judges."
            : $"{Text(model, "label")} is connected. Agents use {Text(model, "agentModel")}{(Text(model, "judgeModel") is { } judge ? $" and judges use {judge}" : "; it doesn't support judges")}."
              + (problem is null ? "" : $" {problem}");
        return Result($"{text}\nThe user {(model is null ? "connects one" : "changes this")} here: {url}", new
        {
            keyForms, connected = model is not null, provider = Text(model, "kind"), agentModel = Text(model, "agentModel"), judgeModel = Text(model, "judgeModel"), problem, connectionsUrl = url
        });
    }

    [Description("Connects an outside tool that speaks MCP and returns its `.aorg` declaration and bindings, ready to paste. Give a url, or a command that runs a server on this computer; the user must approve a command first. Every operation that isn't marked read-only is declared irreversible.")]
    private async Task<CallToolResult> ConnectToolAsync(
        [Description("A short name for the tool, such as `Notes`. It becomes the tool's name in `.aorg`.")] string name,
        [Description("Web address of a remote MCP server, starting with https://.")] string? url = null,
        [Description("Program that runs a local MCP server, such as `npx`.")] string? command = null,
        [Description("Arguments for command.")] string[]? args = null,
        [Description("HTTP headers for url. Refer to a stored secret as ${secret:name}; never write its value.")] Dictionary<string, string>? headers = null,
        [Description("Environment variables for command. Refer to a stored secret as ${secret:name}; never write its value.")] Dictionary<string, string>? env = null,
        [Description("Only these operations: exact names, or patterns with *. Omit for all of them.")] string[]? operations = null,
        [Description(ListenTo)] string? listen_to = null,
        [Description(ListenWith)] JsonElement? listen_with = null,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var (status, body) = await PostAsync(http, "/desktop/tools/inspect", new { name, url, command, args, headers, env, operations, listenTo = listen_to, listenWith = listen_with }, ct);
        if (status == 202)
        {
            var asked = Relay(status, body);
            ((TextContentBlock)asked.Content[0]).Text += "\nAfter they approve, call connect_tool again with the same arguments.";
            return asked;
        }
        if (status >= 300) return Result($"{Text(body, "error")}\nConnections: {Text(body, "connectionsUrl")}", body, isError: true);
        var page = Text(body, "connectionsUrl");
        if (Text(body, "status") != ToolConnection.Connected)
            return Result($"{name} needs the user to sign in. Give them this link, then call connect_tool again with the same arguments: {page}", body);

        var offered = body["operations"]!.AsArray();
        var resources = body["resources"] as JsonArray ?? [];
        var listening = ListenText(name, url, command, args, headers, env, body["listen"] as JsonObject, listen_with, resources, body["events"] as JsonArray ?? []);
        if (offered.Count == 0 && resources.Count > 0) return Result($"{name} is connected. It has no operations, only things to read.\n{listening}", body);
        if (offered.Count == 0 && body["events"] is JsonArray { Count: > 0 }) return Result($"{name} is connected. It has no operations, only things to tell about.\n{listening}", body);
        if (offered.Count == 0) return Error("no_operations", body["offered"]?.GetValue<int>() > 0 ? "None of its operations match." : $"{name} offers no operations.");
        var irreversible = offered.Where(o => Text(o, "effect") == "irreversible").Select(o => Text(o, "name")).ToList();
        var next = new List<string>
        {
            "Add the declaration to the organization's source. Remove operations it doesn't need.",
            "Send the bindings with create_org or propose_change. Drafts still simulate the tool.",
            "The user approves going live (propose_change with go_live)."
        };
        if (irreversible.Count > 0) next.Insert(1, "Put a human approval in front of every irreversible operation, and prove it with an effect rule.");
        body["next"] = new JsonArray(next.Select(n => (JsonNode)n!).ToArray());
        var text = new StringBuilder($"{name} is connected and offers {Count(offered.Count, "operation")}. ");
        text.AppendLine(irreversible.Count == 0 ? "The server marks all of them as read-only." : $"Treated as irreversible, because the server doesn't mark them read-only: {string.Join(", ", irreversible)}.");
        text.AppendLine($"\nDeclaration:\n{Text(body, "aorg")}\nBindings:\n{Text(body, "bindings")}\nNext:");
        foreach (var step in next) text.AppendLine($"- {step}");
        text.AppendLine().Append(listening);
        return Result(text.ToString().TrimEnd(), body);
    }

    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string ListenTo = "To have an organization listen to this service: the event it tells about, or the operation or resource to read, exactly as the server names it. Prefer an event when there is one. Returns the shape of what arrives (names and kinds, no values) and bindings to complete.";
    private const string ListenWith = "Arguments for listen_to, as an object. If reading fails, the error says what the operation accepts.";

    /// <summary>A value as TOML writes it: an object is an inline table, and nothing is left out because TOML has no word for it.</summary>
    private static string Toml(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "{ " + string.Join(", ", value.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => $"{JsonSerializer.Serialize(p.Name, PlainJson)} = {Toml(p.Value)}")) + " }",
        JsonValueKind.Array => "[" + string.Join(", ", value.EnumerateArray().Where(v => v.ValueKind != JsonValueKind.Null).Select(Toml)) + "]",
        JsonValueKind.String => JsonSerializer.Serialize(value.GetString(), PlainJson),
        _ => value.GetRawText()
    };

    /// <summary>How to listen, with the shape of the result when one was asked for. The AI app fills in the rest.</summary>
    private static string ListenText(string name, string? url, string? command, string[]? args, Dictionary<string, string>? headers, Dictionary<string, string>? env,
        JsonObject? listen, JsonElement? with, JsonArray resources, JsonArray events)
    {
        var tells = events.Count == 0 ? "" : $" It tells about these by itself, which is the best way: {string.Join(", ", events.Take(50).Select(e => e!.ToString()))}{(events.Count > 50 ? ", ..." : "")}.";
        var readable = resources.Count == 0 ? "" : $" Resources: {string.Join(", ", resources.Take(20).Select(r => Text(r, "uri")))}{(resources.Count > 20 ? ", ..." : "")}.";
        if (listen is null) return $"To have an organization act when something changes in {name}, call connect_tool again with listen_to.{tells}{readable}";
        var reads = Text(listen, "reads");
        if (listen["askAgain"] is not null) return $"Reading {reads} needs the user's approval. Call connect_tool again with the same arguments to ask for it.";
        static string Quote(string? text) => JsonSerializer.Serialize(text, PlainJson);
        var shape = listen["shape"]!;
        var told = listen["told"] is not null;
        if (told && !listen["byItself"]!.GetValue<bool>()) return $"{reads} is only told by calling a web address, which aorg doesn't have. Listen to an operation or resource instead.";
        var plain = !told && shape is JsonValue;
        var toml = new StringBuilder("[events.<name>]\n");
        toml.AppendLine(url is not null ? $"url = {Quote(url)}" : $"command = {Quote(command)}");
        if (args is { Length: > 0 } && url is null) toml.AppendLine($"args = [{string.Join(", ", args.Select(Quote))}]");
        foreach (var (key, value) in (url is not null ? headers : env) ?? []) toml.AppendLine($"{(url is not null ? "header" : "env")}.{key} = {Quote(value)}");
        toml.AppendLine($"{(told ? "event" : listen["resource"]!.GetValue<bool>() ? "resource" : "tool")} = {Quote(reads)}");
        if (with is { ValueKind: JsonValueKind.Object } given) foreach (var argument in given.EnumerateObject()) toml.AppendLine($"with.{argument.Name} = {Toml(argument.Value)}");
        if (!told) toml.AppendLine("every = \"5m\"");
        if (!plain && !told) toml.AppendLine("items = \"<path of the list>\"      # one message for each new item in it\nid = \"<path in an item>\"         # what makes an item new");
        toml.AppendLine("message = \"<Message>\"\nsender = \"<Sender>\"              # must match a checked input");
        toml.Append(plain ? "map.<field> = \"$result\"         # the whole text, when it changes. $previous is the text before" : told ? "map.<field> = \"data.<path>\"" : "map.<field> = \"<path in an item>\"");
        if (told) return $"{reads}: {Text(listen, "description")}\nEach one looks like this: {shape.ToJsonString()}\nArguments it accepts, as with.<name>: {Text(listen, "accepts")}\n\nTo listen to it, complete these bindings and add them to the organization's:\n{toml}\n"
            + "Drafts don't listen: try the message with send_work. Listening starts when the user approves going live, with what happens from then on.";
        return $"Result of {reads}: {(plain ? "plain text" : shape.ToJsonString())}\n\nTo listen to it, complete these bindings and add them to the organization's:\n{toml}\n"
            + (plain ? "" : "For a result that isn't a list, leave out items and id, and use map.<field> = \"$result\": one message with the whole result when it changes.\n")
            + "Drafts don't listen: try the message with send_work. Listening starts when the user approves going live, with what appears from then on.";
    }

    [Description("Connects an outside tool that speaks MCP and returns its `.aorg` declaration and bindings, ready to paste. Every operation that isn't marked read-only is declared irreversible. This server can't run programs or reach private networks.")]
    private Task<CallToolResult> ConnectWebToolAsync(
        [Description("A short name for the tool, such as `Notes`. It becomes the tool's name in `.aorg`.")] string name,
        [Description("Web address of the MCP server, starting with https://.")] string url,
        [Description("HTTP headers. Refer to a stored secret as ${secret:name}; never write its value.")] Dictionary<string, string>? headers = null,
        [Description("Only these operations: exact names, or patterns with *. Omit for all of them.")] string[]? operations = null,
        [Description(ListenTo)] string? listen_to = null,
        [Description(ListenWith)] JsonElement? listen_with = null,
        CancellationToken ct = default)
        => ConnectToolAsync(name, url, headers: headers, operations: operations, listen_to: listen_to, listen_with: listen_with, ct: ct);

    [Description("Lists starter organizations with what each is for. Offer a fitting one before writing your own.")]
    private static CallToolResult ListTemplates()
    {
        var templates = DesktopTemplates.All;
        return Result(templates.Count == 0
            ? "There are no templates. Call get_authoring_guide to write an organization."
            : string.Join('\n', templates.Select(t => $"- {t.Id}: {t.Title}. {t.Description}{(t.NeedsModel ? " Needs an AI model." : "")}")) + "\nCall get_template for one's source.",
            new { templates = templates.Select(t => new { t.Id, t.Title, t.Description, whenToUse = t.About["whenToUse"], t.NeedsModel }) });
    }

    [Description("Returns a starter organization: its source, what each person decides, and the first message to send. Create it as it is with create_org, or change it first.")]
    private static CallToolResult GetTemplate([Description("An id from list_templates.")] string id)
    {
        if (DesktopTemplates.All.FirstOrDefault(t => t.Id == id) is not { } template)
            return Error("unknown_template", $"There is no template '{id}'. Call list_templates.");
        var start = template.About["start"]!;
        var text = $"""
            {template.Title}: {template.Description}
            {(template.NeedsModel ? "It needs an AI model (connect_model).\n" : "")}People: {Join(template.About["roles"] as JsonArray ?? [], r => $"{Text(r, "name")} ({Text(r, "decides")})", "none")}
            Tools: {Join(template.About["tools"] as JsonArray ?? [], t => $"{Text(t, "name")} ({Text(t, "purpose")})", "none")}
            Try it: send_work with message {Text(start, "message")}, sender {Text(start, "sender")} and payload {start["payload"]?.ToJsonString()}

            Source:
            {template.Source}
            """;
        return Result(text, new
        {
            template.Id, template.Title, template.Description, template.NeedsModel, start, roles = template.About["roles"], tools = template.About["tools"], template.Source
        });
    }

    private static IEnumerable<string> EventLines(JsonObject org)
    {
        foreach (var e in org["events"] as JsonArray ?? [])
        {
            var state = Text(e, "state") switch
            {
                "draft" => "starts when it goes live",
                "org_paused" => "stopped while the organization is paused",
                "paused" => "paused",
                "limit" => $"stopped itself after {e!["limit"]} messages in an hour; the user starts it again here: {Text(org, "connectionsUrl")}",
                "problem" => $"has a problem: {Text(e, "problem")}{(e!["needsSignIn"]!.GetValue<bool>() ? $" The user fixes this here: {Text(org, "connectionsUrl")}" : " It keeps trying")}",
                "starting" => "about to start",
                _ => "listening"
            };
            var forgets = e!["told"]?.GetValue<bool>() == true && e["forgets"]?.GetValue<bool>() == true ? " The service keeps no past events, so what happens while this isn't connected is lost." : "";
            yield return $"Listens to {Text(e, "reads")} at {Text(e, "from")} {Text(e, "often")} as {Text(e, "message")}: {state}. {Count((int)e!["delivered"]!.GetValue<long>(), "message")} so far."
                + (Text(e, "mayHaveMissedAt") is not null ? (e["told"]?.GetValue<bool>() == true ? " It may have missed some." : " It may have missed some: everything it saw was new at one check.") : "") + forgets
                + (e["skipped"] is JsonArray { Count: > 0 } skipped ? $" Skipped: {string.Join(" ", skipped.Select(s => Text(s, "reason")).Distinct())}" : "");
        }
    }

    private static IEnumerable<string> ConnectionLines(JsonObject org)
    {
        var connections = org["connections"];
        var page = Text(org, "connectionsUrl");
        var asks = false;
        if (Text(connections, "modelProblem") is { } problem)
        {
            asks = true;
            yield return $"AI: {problem}{(Text(org, "mode") == "draft" ? " Everything else runs without it." : "")}";
        }
        if (connections?["spend"] is JsonObject spend)
        {
            var (today, limit) = (spend["todayUsd"]!.GetValue<decimal>(), spend["dailyUsd"]!.GetValue<decimal>());
            var reached = spend["reached"]!.GetValue<bool>();
            asks |= reached;
            yield return $"AI spending today: {SpendMeter.Money(today)} of {SpendMeter.Money(limit)}."
                + (reached ? $" The daily limit is reached: AI calls are stopped until {spend["resetsAt"]!.GetValue<DateTimeOffset>():yyyy-MM-dd HH:mm}, unless the user raises it." : "")
                + (Text(spend, "note") is { } note ? $" {note}" : "");
        }
        if (connections?["reconnect"] is JsonArray { Count: > 0 } tools)
        {
            asks = true;
            yield return $"Reconnect: the user has to sign in again to {Join(tools, t => t!.GetValue<string>(), "")} before this organization can use it.";
        }
        if (asks) yield return $"The user fixes this here: {page}";
    }

    private static async Task<string> PageLinkAsync(HttpClient http, string page, CancellationToken ct)
    {
        var (_, ticket) = await PostAsync(http, "/owner/api/ticket", new { next = page }, ct);
        return Text(ticket, "url")!;
    }
}
