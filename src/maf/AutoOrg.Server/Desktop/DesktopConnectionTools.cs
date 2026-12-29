using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>The tools that connect a model or an outside service, and the starter organizations.</summary>
internal sealed partial class DesktopTools
{
    [Description("Shows which AI model organizations here use, and gives the link where the user connects one. The user signs in or enters a key there; never ask for a key in chat.")]
    private async Task<CallToolResult> ConnectModelAsync(
        [Description("What the user wants to use: `openrouter` (sign in, one account for many models), `copilot` (a GitHub token) or `api_key` (a key for any OpenAI-compatible service).")] string? provider = null,
        CancellationToken ct = default)
    {
        if (provider is not (null or ModelConnections.OpenRouter or ModelConnections.Copilot or ModelConnections.ApiKey))
            return Error("unknown_provider", "provider must be openrouter, copilot or api_key.");
        using var http = await ConnectAsync(ct);
        var model = (await GetAsync(http, "/desktop/connections", ct))["model"] as JsonObject;
        var url = await PageLinkAsync(http, $"{DesktopConnections.Page}{(provider is null ? "" : $"?model={provider}")}", ct);
        var problem = Text(model, "problem");
        var text = model is null ? "No AI model is connected. Organizations run without one, except for their AI agents and judges."
            : $"{Text(model, "label")} is connected. Agents use {Text(model, "agentModel")}{(Text(model, "judgeModel") is { } judge ? $" and judges use {judge}" : "; it doesn't support judges")}."
              + (problem is null ? "" : $" {problem}");
        return Result($"{text}\nThe user {(model is null ? "connects one" : "changes this")} here: {url}", new
        {
            connected = model is not null, provider = Text(model, "kind"), agentModel = Text(model, "agentModel"), judgeModel = Text(model, "judgeModel"), problem, connectionsUrl = url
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
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var (status, body) = await PostAsync(http, "/desktop/tools/inspect", new { name, url, command, args, headers, env, operations }, ct);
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
        return Result(text.ToString().TrimEnd(), body);
    }

    [Description("Connects an outside tool that speaks MCP and returns its `.aorg` declaration and bindings, ready to paste. Every operation that isn't marked read-only is declared irreversible. This server can't run programs or reach private networks.")]
    private Task<CallToolResult> ConnectWebToolAsync(
        [Description("A short name for the tool, such as `Notes`. It becomes the tool's name in `.aorg`.")] string name,
        [Description("Web address of the MCP server, starting with https://.")] string url,
        [Description("HTTP headers. Refer to a stored secret as ${secret:name}; never write its value.")] Dictionary<string, string>? headers = null,
        [Description("Only these operations: exact names, or patterns with *. Omit for all of them.")] string[]? operations = null,
        CancellationToken ct = default)
        => ConnectToolAsync(name, url, headers: headers, operations: operations, ct: ct);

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
