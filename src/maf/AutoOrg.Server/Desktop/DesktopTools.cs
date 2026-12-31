using AutoOrg.Core;
using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutoOrg.Server;

/// <summary>
/// The tools an AI app gets. Each returns a plain-language answer plus the same facts as structured content. Nothing here is
/// an authority: the host enforces what an agent may do, and these tools relay its answer.
/// </summary>
internal sealed partial class DesktopTools(IHostLink host)
{
    private const int MaxReadBytes = 900_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public IEnumerable<McpServerTool> Create(string? mapUri)
    {
        yield return Tool(GetAuthoringGuide, "get_authoring_guide", "Get the authoring guide", readOnly: true);
        yield return Tool(ListTemplates, "list_templates", "List starter organizations", readOnly: true);
        yield return Tool(GetTemplate, "get_template", "Get a starter organization", readOnly: true);
        yield return Tool(VerifyOrg, "verify_org", "Check an organization", readOnly: true);
        yield return Tool(CreateOrgAsync, "create_org", "Create a draft organization");
        yield return Tool(ListOrgsAsync, "list_orgs", "List organizations", readOnly: true);
        yield return Tool(SendWorkAsync, "send_work", "Send work to an organization", openWorld: true);
        yield return Tool(GetStatusAsync, "get_status", "Follow sent work", readOnly: true);
        yield return Tool(ShowOrgAsync, "show_org", "Show an organization on a live map", readOnly: true, meta: mapUri is null ? null : MapApp.ToolMeta(mapUri));
        yield return Tool(SimulateDecisionAsync, "simulate_decision", "Answer a decision in a draft");
        yield return Tool(ListApprovalsAsync, "list_approvals", "See what waits for the user", readOnly: true);
        yield return Tool(ProposeChangeAsync, "propose_change", "Change an organization or take it live", destructive: true);
        yield return Tool(ConnectModelAsync, "connect_model", "Connect an AI model", readOnly: true);
        yield return Tool(host.IsLocal ? ConnectToolAsync : ConnectWebToolAsync, "connect_tool", "Connect an outside tool", openWorld: true);
        yield return Tool(PauseOrgAsync, "pause_org", "Pause or resume an organization");
        yield return Tool(DeleteOrgAsync, "delete_org", "Delete an organization", destructive: true);
        yield return host.IsLocal ? Tool(MoveOrgAsync, "move_org", "Move an organization to a server", destructive: true)
            : Tool(ReceiveOrgAsync, OutgoingMoves.RemoteTool, "Take in an organization", meta: new JsonObject { ["ui"] = new JsonObject { ["visibility"] = new JsonArray("app") } });
        if (mapUri is not null)
            yield return Tool(MissionReadAsync, "mission_read", "Read data for the map", readOnly: true, meta: MapApp.AppOnlyToolMeta(mapUri));
    }

    private static McpServerTool Tool(Delegate method, string name, string title, bool readOnly = false, bool destructive = false,
        bool openWorld = false, JsonObject? meta = null)
        => McpServerTool.Create(method, new McpServerToolCreateOptions
        {
            Name = name, Title = title, ReadOnly = readOnly, Destructive = destructive, OpenWorld = openWorld, Idempotent = readOnly, Meta = meta
        });

    // ---------------------------------------------------------------- authoring

    [Description("Returns how to write an organization: the .aorg language, a complete example, and how drafts, tools and approvals work here. Read it before writing source.")]
    private static CallToolResult GetAuthoringGuide(
        [Description("`author` (default) to write an organization, `connect` to bind its tools to real services, or a reference page: `declarations`, `cognition-and-actors`, `verification-and-enterprise`, `expressions-and-diagnostics`, `lexical-and-keywords`.")] string topic = "author")
    {
        var name = topic switch { "author" => "skills/auto-org-author/SKILL.md", "connect" => "skills/auto-org-implement/SKILL.md", _ => $"guide/{topic}.md" };
        using var stream = typeof(DesktopTools).Assembly.GetManifestResourceStream(name);
        if (stream is null)
            return Error("unknown_topic", $"There is no topic '{topic}'. Use author, connect, declarations, cognition-and-actors, verification-and-enterprise, expressions-and-diagnostics or lexical-and-keywords.");
        using var reader = new StreamReader(stream);
        var text = FrontMatter().Replace(reader.ReadToEnd().ReplaceLineEndings("\n"), "", 1);
        return new CallToolResult { Content = [new TextContentBlock { Text = topic is "author" or "connect" ? $"{DesktopGuide}\n\n{text}" : text }] };
    }

    private const string DesktopGuide = """
        # Using this here
        Use the tools verify_org, create_org, propose_change and send_work instead of the `aorg` command line; the command-line steps below don't apply.
        - Every message sent from outside needs an `input Sender: Message -> Actor` line in a `verify` block that has at least one invariant. send_work accepts only those. A `role` can't be a sender: roles only answer approvals and tasks.
        - Decide with the user which actions need a person. For those, put a `role` and an `approval` in front of the irreversible tool and prove it with an `effect` block. Reminders and small amounts can run alone. Never give an irreversible tool to an agent.
        - Try the whole path in the draft: send_work, then simulate_decision to answer as the person would, then get_status. Approvals expire, so handle `on timeout`.
        - Drafts simulate every tool, so no bindings are needed to try one. To go live, each tool needs a `[tools.<Name>]` section in `bindings` (topic `connect`).
        - Bindings can't read environment variables. Refer to stored secrets as `${secret:name}`. Storage, approvals and server settings are managed for you.
        - To act when something happens in another app, let the organization listen to it: connect_tool with listen_to returns `[events.<name>]` bindings to complete. It works with any MCP server that has something to read.
        - connect_tool writes the tool declaration and its bindings for an MCP server. Never ask the user for a key or password: they type those on the connections page.
        - Leave model settings out of bindings. Tier names that aren't bound use the model the user connected (connect_model).
        - Prefer organizations without AI agents unless the work needs judgement or writing: they are cheaper, and run without a model.
        """;

    [Description("Checks source without creating anything. Every problem has a code, usually a line, and how to fix it; a broken rule includes the steps that break it. Fix and repeat until it passes.")]
    private static CallToolResult VerifyOrg([Description("Complete .aorg source.")] string source) => Describe(SpecCheck.Run(source));

    private static CallToolResult Describe(SpecCheckResult check)
    {
        var text = new StringBuilder();
        if (check.Ok)
        {
            text.AppendLine(check.UntestedRules.Count == 0 ? "Passed."
                : $"Passed, but these rules were never put to the test, so they prove nothing yet: {string.Join(", ", check.UntestedRules)}. Check that the situation they describe can happen within the bounds.");
            text.AppendLine($"Checked rules: {string.Join(", ", check.CheckedRules)} ({check.StatesExplored:N0} situations explored within the stated bounds).");
        }
        else text.AppendLine($"{check.Problems.Count} problem{(check.Problems.Count == 1 ? "" : "s")} to fix.");
        foreach (var p in check.Problems)
        {
            text.AppendLine($"\n[{p.Code}]{(p.Line is { } line ? $" line {line}" : "")}: {p.Message}\nFix: {p.Fix}");
            foreach (var step in p.Trace ?? []) text.AppendLine($"  {step}");
        }
        if (check.Warnings.Count > 0) text.AppendLine("\nNotes:");
        foreach (var w in check.Warnings.Take(10)) text.AppendLine($"- [{w.Code}]{(w.Line is { } line ? $" line {line}" : "")} {w.Message}");
        if (check is { Ok: true, Spec: { } spec } && spec.Agents.Count + spec.Judges.Count > 0)
            text.AppendLine($"\nIt uses AI ({string.Join(", ", spec.Agents.Select(a => a.Name).Concat(spec.Judges.Select(j => j.Name)))}), so it needs a connected model. connect_model shows whether there is one. Everything else runs without it.");
        return Result(text.ToString().TrimEnd(), check, isError: !check.Ok);
    }

    // ---------------------------------------------------------------- lifecycle

    [Description("Creates a draft organization from source that passes verify_org. It starts running at once and keeps running after this chat closes, with every outside tool simulated.")]
    private async Task<CallToolResult> CreateOrgAsync(
        [Description("Short id: letters, digits, - and _. For example `front-desk`.")] string org_id,
        [Description("Complete .aorg source.")] string source,
        [Description("Optional TOML bindings (see get_authoring_guide topic `connect`). Drafts use only its model settings.")] string? bindings = null,
        CancellationToken ct = default)
    {
        if (!OrgIdValidator.IsValid(org_id)) return Error("invalid_id", "org_id must be 1 to 64 letters, digits, - or _, starting with a letter or digit.");
        if (SpecCheck.Run(source) is { Ok: false } check) return Describe(check);
        using var http = await ConnectAsync(ct);
        using (var existing = await http.GetAsync(OrgPath(org_id), ct))
            if (existing.StatusCode != HttpStatusCode.NotFound)
                return Error("exists", $"'{org_id}' already exists. Use propose_change to change it, or choose another id.");
        var (status, body) = await PostAsync(http, $"/v1/orgs/{org_id}/deploy", new { aorgSource = source, bindingsToml = bindings }, ct);
        if (status >= 300) return Relay(status, body);
        return await ShowOrgAsync(org_id, ct);
    }

    [Description("Lists every organization on this computer with its mode, state and how many decisions wait for the user.")]
    private async Task<CallToolResult> ListOrgsAsync(CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var orgs = (await GetAsync(http, "/v1/orgs", ct))["orgs"]!.AsArray();
        var tasks = (await GetAsync(http, "/owner/api/items", ct))["tasks"]!.AsArray();
        var rows = orgs.Select(o => new
        {
            orgId = Text(o, "orgId"), title = Text(o, "orgName"), mode = Text(o, "toolMode") ?? "draft", status = Text(o, "status"),
            waiting = tasks.Count(t => Text(t, "orgId") == Text(o, "orgId"))
        }).ToList();
        var text = rows.Count == 0
            ? "There are no organizations yet. Call get_authoring_guide to build one."
            : string.Join('\n', rows.Select(r => $"- {r.orgId}: {r.title}, {r.mode}, {r.status}{(r.waiting > 0 ? $", {Count(r.waiting, "decision")} waiting for the user" : "")}"));
        return Result(text, new { orgs = rows });
    }

    [Description("Shows an organization: how it is wired, what it is doing now, what waits for the user, work that keeps failing, and the results it sent out in the last day, whoever started the work. AI apps that support it display a live map. Omit org_id to choose from all of them.")]
    private async Task<CallToolResult> ShowOrgAsync(
        [Description("The organization's id.")] string? org_id = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(org_id)) return await ListOrgsAsync(ct);
        using var http = await ConnectAsync(ct);
        var (status, org) = await SendAsync(http, HttpMethod.Get, OrgPath(org_id), null, ct);
        // Stopped, which isn't a mistake in the question.
        if (status == 409) return Result(Text(org, "error")!, new { orgId = org_id, title = Text(org, "orgName"), status = Text(org, "status"), summary = Text(org, "error") });
        if (status >= 300) return Relay(status, org);

        var mode = Text(org, "mode")!;
        var state = Text(org, "status")!;
        var waiting = org["waitingForOwner"]!.AsArray();
        var tools = org["tools"]!.AsArray();
        var agents = org["agents"]!.AsArray();
        var summary = $"{Text(org, "orgName")} is {(mode == "draft" ? "a draft (tools are simulated)" : "live")} and {state}. "
            + (waiting.Count > 0 ? $"{Count(waiting.Count, "decision")} waiting for the user." : "Nothing waits for the user.");
        var failing = org["failing"]!.AsArray();
        if (failing.Count > 0) summary += $" {Count(failing.Count, "problem")} with its work.";

        var text = new StringBuilder(summary).AppendLine();
        text.AppendLine($"Accepts: {Join(org["inputs"]!.AsArray(), i => $"{Text(i, "message")} from {Text(i, "sender")} ({Fields(i)})", "nothing")}");
        text.AppendLine($"People: {Join(org["roles"]!.AsArray(), r => r!.GetValue<string>(), "none")}");
        text.AppendLine($"AI agents: {Join(agents, a => Text(a, "name")!, "none")}");
        text.AppendLine($"Tools: {Join(tools, t => Text(t, "name")
            + (t!["irreversible"]!.GetValue<bool>() ? " (irreversible)" : "") + (t["connected"]!.GetValue<bool>() ? "" : " (not connected)"), "none")}");
        foreach (var task in waiting)
            text.AppendLine($"Waiting: {Text(task, "roleName")} to decide {Text(task, "taskName")} {task!["contextArgs"]?.ToJsonString()}");
        if (waiting.Count > 0) text.AppendLine($"The user decides here: {Text(org, "approvalsUrl")}");
        foreach (var work in failing)
            text.AppendLine(work!["stopped"]!.GetValue<bool>()
                ? $"Stopped: {Text(work, "effect")} failed and isn't tried again ({Count(work["count"]!.GetValue<int>(), "item")}, first at {Text(work, "since")})."
                : $"Delayed: {Text(work, "effect")} has kept failing since {Text(work, "since")} ({Count(work["count"]!.GetValue<int>(), "item")}). It is still being retried, so don't send the work again.");
        if (failing.Count > 0) text.AppendLine($"Only the user can retry it, stop it or send it again, here: {Text(org, "delayedUrl")}");
        foreach (var line in EventLines(org).Concat(ConnectionLines(org))) text.AppendLine(line);
        var sent = org["sent"] as JsonArray;
        // Said even when there is nothing: that older results are gone doesn't mean there never were any.
        if (sent is not null) text.AppendLine(sent.Count > 0 ? "What it sent out in the last day, newest last:" : "It sent out nothing in the last day. Older results aren't kept.");
        foreach (var o in sent ?? []) text.AppendLine($"- {Text(o, "at")} {Text(o, "message")} {Text(o, "data")}");
        var activity = org["activity"]!.AsArray();
        if (activity.Count > 0) text.AppendLine("Recent activity:");
        foreach (var e in activity.TakeLast(6)) text.AppendLine($"- {Text(e, "principal")}: {Text(e, "detail")}");
        text.Append($"Full view: {Text(org, "missionUrl")}");
        return Result(text.ToString(), new
        {
            orgId = org_id, title = Text(org, "orgName"), mode, status = state, summary, waiting = waiting.Count, failing, delayedUrl = failing.Count > 0 ? Text(org, "delayedUrl") : null,
            connections = org["connections"], events = org["events"], inputs = org["inputs"], sent, missionUrl = Text(org, "missionUrl"), approvalsUrl = Text(org, "approvalsUrl")
        });
    }

    [Description("Changes an organization's source or bindings, or takes a draft live so its tools are real. Drafts change at once. A live organization changes only after the user approves: give them the consentUrl.")]
    private async Task<CallToolResult> ProposeChangeAsync(
        [Description("The organization's id.")] string org_id,
        [Description("Complete new .aorg source. Omit to keep the current source.")] string? source = null,
        [Description("Complete new TOML bindings. Omit to keep the current bindings.")] string? bindings = null,
        [Description("True to connect its real tools. The user must approve.")] bool go_live = false,
        CancellationToken ct = default)
    {
        if (source is null && bindings is null && !go_live) return Error("nothing_to_do", "Give source, bindings or go_live.");
        if (source is not null && SpecCheck.Run(source) is { Ok: false } check) return Describe(check);
        using var http = await ConnectAsync(ct);
        var (found, org) = await SendAsync(http, HttpMethod.Get, OrgPath(org_id), null, ct);
        if (found >= 300) return Relay(found, org);
        var draft = Text(org, "mode") == "draft";
        string? restarted = null;

        if (source is not null || bindings is not null)
        {
            if (!draft && go_live) return Error("already_live", $"'{org_id}' is already live. Send the change without go_live.");
            var nextSource = source ?? Text(org, "source")!;
            var change = new { aorgSource = nextSource, bindingsToml = bindings ?? Text(org, "bindings") };
            var (diffStatus, diff) = await PostAsync(http, $"/v1/orgs/{org_id}/diff", new { aorgSource = nextSource }, ct);
            if (diffStatus >= 300) return Relay(diffStatus, diff);
            var compatible = diff["canHotSwap"]?.GetValue<bool>() == true;
            if (!compatible && !draft)
                return Error("incompatible", $"This changes messages or stored data that live work depends on ({Text(diff, "detail")}). Create a new organization instead, then retire this one.");
            if (!compatible)
            {
                if (change.bindingsToml is { Length: > 0 } toml)
                    try { DesktopProfile.ParseAnywhere(toml); }
                    catch (Exception ex) when (ex is OrgBindingsValidationException or FormatException) { return Error("invalid_bindings", $"{ex.Message} The draft is unchanged."); }
                // The new messages or fields don't fit what the draft stored, so it starts over.
                var waiting = org["waitingForOwner"]!.AsArray().Count;
                restarted = "This change doesn't fit what the draft had stored, so the draft started over: earlier test work"
                    + (waiting > 0 ? $", {Count(waiting, "waiting decision")}" : "") + " and old receipts are gone.";
                var (deleted, reason) = await SendAsync(http, HttpMethod.Delete, $"/v1/orgs/{org_id}", null, ct);
                if (deleted >= 300) return Relay(deleted, reason);
            }
            var (status, body) = await PostAsync(http, $"/v1/orgs/{org_id}/{(compatible ? "upgrade" : "deploy")}", change, ct);
            if (status != 200)
            {
                if (!compatible) await PostAsync(http, $"/v1/orgs/{org_id}/deploy", new { aorgSource = Text(org, "source"), bindingsToml = Text(org, "bindings") }, ct);
                return Relay(status, body);
            }
        }
        if (go_live)
        {
            var (status, body) = await PostAsync(http, $"/v1/orgs/{org_id}/mode", new { mode = "live" }, ct);
            if (status != 200) return Relay(status, body);
        }
        var shown = await ShowOrgAsync(org_id, ct);
        if (restarted is not null) shown.Content.Insert(0, new TextContentBlock { Text = restarted });
        return shown;
    }

    [Description("Stops an organization from taking new work, or lets it start again. Work it already accepted is kept. Resuming a live organization needs the user's approval.")]
    private async Task<CallToolResult> PauseOrgAsync(
        [Description("The organization's id.")] string org_id,
        [Description("False to resume.")] bool paused = true,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var (status, body) = await PostAsync(http, $"/v1/orgs/{Uri.EscapeDataString(org_id)}/{(paused ? "pause" : "resume")}", new { }, ct);
        return status == 200 ? Result($"'{org_id}' is {(paused ? "paused" : "active")}.", new { orgId = org_id, status = paused ? "paused" : "active" }) : Relay(status, body);
    }

    [Description("Deletes an organization. Drafts go at once; a live one needs the user's approval.")]
    private async Task<CallToolResult> DeleteOrgAsync([Description("The organization's id.")] string org_id, CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var (status, body) = await SendAsync(http, HttpMethod.Delete, $"/v1/orgs/{Uri.EscapeDataString(org_id)}", null, ct);
        return status == 200 ? Result($"'{org_id}' was deleted.", new { orgId = org_id, deleted = true }) : Relay(status, body);
    }

    [Description("Moves an organization, with its records and waiting decisions, from this computer to a hosted aorg server the user has an account on. The user signs in there, approves here, and accepts it there. It never runs in both places. Call it again to see how far it is.")]
    private async Task<CallToolResult> MoveOrgAsync(
        [Description("The organization's id.")] string org_id,
        [Description("Address of the hosted server, such as https://host.")] string? to = null,
        [Description("The id it gets there. Omit to keep its id.")] string? new_id = null,
        [Description("True to keep it here after all. Possible until the user accepts it there.")] bool cancel = false,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        if (cancel)
        {
            var (status, body) = await SendAsync(http, HttpMethod.Delete, $"/v1/orgs/{Uri.EscapeDataString(org_id)}/move", null, ct);
            return Relay(status, body);
        }
        var (found, org) = await SendAsync(http, HttpMethod.Get, OrgPath(org_id), null, ct);
        if (found == 409) return Result(Text(org, "error")!, new { orgId = org_id, status = Text(org, "status") });
        if (found >= 300) return Relay(found, org);
        if (!Uri.TryCreate(to, UriKind.Absolute, out var server)) return Error("invalid_address", "Give the server's address in `to`, starting with https://.");
        // The server is connected like any other tool: its owner signs in on the connections page.
        var name = "aorg-" + string.Concat(server.Authority.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
        if (name.Length > 40) name = name[..40];
        var (connected, connection) = await PostAsync(http, "/desktop/tools/inspect", new { name, url = OutgoingMoves.Address(server.GetLeftPart(UriPartial.Authority)) }, ct);
        if (connected >= 300) return Relay(connected, connection);
        if (Text(connection, "status") != ToolConnection.Connected)
            return Result($"The user has to sign in to {server.Host} first. Give them this link, then call move_org again with the same arguments: {Text(connection, "connectionsUrl")}", connection);
        var (moving, reply) = await PostAsync(http, $"/v1/orgs/{Uri.EscapeDataString(org_id)}/move", new { to, @as = new_id }, ct);
        var asked = Relay(moving, reply);
        if (moving == 202) ((TextContentBlock)asked.Content[0]).Text += "\nAfter they approve, call move_org again: it gives the link where they accept it on the other server.";
        return asked;
    }

    [Description("Used by aorg on a user's computer to hand over an organization. Not for models: use move_org there.")]
    private async Task<CallToolResult> ReceiveOrgAsync(
        [Description("check, offer, status, activate or withdraw.")] string step,
        string? transfer_id = null, string? name = null, string? source = null, string? bindings = null, string? parcel = null, string? sha256 = null, string? release_sha256 = null, string? withdrawal_sha256 = null, string? release = null,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var path = $"/desktop/moves/{Uri.EscapeDataString(transfer_id ?? "")}";
        if (step != "check" && string.IsNullOrEmpty(transfer_id)) return Error("invalid_arguments", "transfer_id is missing.");
        var (status, body) = step switch
        {
            "check" => await PostAsync(http, "/desktop/moves/check", new { name, source, bindings }, ct),
            "offer" => await SendAsync(http, HttpMethod.Put, path, new { name, parcel, sha256, releaseSha256 = release_sha256, withdrawalSha256 = withdrawal_sha256 }, ct),
            "status" => await SendAsync(http, HttpMethod.Get, path, null, ct),
            "activate" => await PostAsync(http, $"{path}/activate", new { release }, ct),
            "withdraw" => await PostAsync(http, $"{path}/withdraw", new { release }, ct),
            _ => (400, new JsonObject { ["error"] = "step must be check, offer, status, activate or withdraw." })
        };
        return status < 300 ? Result(Text(body, "phase") ?? "ok", body) : Relay(status, body);
    }

    // ---------------------------------------------------------------- work

    [Description("Sends one message to an organization and waits briefly. show_org lists the messages it accepts with their fields. If the result isn't final, follow it with get_status.")]
    private async Task<CallToolResult> SendWorkAsync(
        [Description("The organization's id.")] string org_id,
        [Description("Message name.")] string message,
        [Description("The message's fields.")] JsonElement payload,
        [Description("Who it comes from. Needed only when several senders can send this message.")] string? sender = null,
        [Description("Which part receives it. Needed only when several can.")] string? target = null,
        [Description("Reuse the same key when retrying, so the work is done once.")] string? idempotency_key = null,
        [Description("Seconds to wait for a result, up to 55.")] double wait_sec = 15,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var (status, body) = await PostAsync(http, $"{OrgPath(org_id)}/work",
            new { message, payload, sender, target, idempotencyKey = idempotency_key, waitSec = wait_sec }, ct);
        return DescribeWork(org_id, status, body);
    }

    [Description("Returns the current state and results of work sent with send_work.")]
    private async Task<CallToolResult> GetStatusAsync(
        [Description("The organization's id.")] string org_id,
        [Description("The receipt_id from send_work.")] string receipt_id,
        [Description("Seconds to wait for it to finish, up to 55.")] double wait_sec = 0,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var wait = wait_sec.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (status, body) = await SendAsync(http, HttpMethod.Get, $"{OrgPath(org_id)}/work/{Uri.EscapeDataString(receipt_id)}?wait={wait}", null, ct);
        return DescribeWork(org_id, status, body);
    }

    private static CallToolResult DescribeWork(string orgId, int status, JsonObject body)
    {
        body.Remove("next");
        body["org_id"] = orgId;
        var state = Text(body, "status");
        var receipt = Text(body, "receipt_id");
        var outputs = body["outputs"] as JsonArray ?? [];
        var results = outputs.Count == 0 ? "" : " Results: " + string.Join("; ", outputs.Select(o => $"{Text(o, "msgType")} {o!["payload"]?.ToJsonString()}"));
        var text = state switch
        {
            "completed" => Text(body, "outcome") switch
            {
                "guard_blocked" => "Ignored: a `require` in the handler was not met, so nothing happened. That is expected for a repeat or an out-of-order message.",
                "stashed" => "Held: the organization keeps this message until it is ready for it (`stash_until`).",
                "duplicate_ignored" => "Already handled: this repeats earlier work, so nothing was done again.",
                _ => outputs.Count == 0 ? "Finished. It produced no results." : $"Finished.{results}"
            },
            "awaiting_role_task" => $"Waiting for {Join(body["pending_role_tasks"]!.AsArray(), t => $"{Text(t, "role")} to decide {Text(t, "task")}", "a decision")}. "
                + $"Only the user can decide; call list_approvals for the link, then get_status with receipt_id {receipt}.{results}",
            "incomplete" => $"{Text(body, "error")} It may still be retried: show_org says so. Don't send it again before you checked.",
            "pending" => $"Still working. Call get_status with receipt_id {receipt}.",
            _ => Text(body, "error") ?? $"The work ended as '{state}'."
        };
        return Result(text, body, isError: status >= 300 || state is "failed" or "rejected");
    }

    [Description("Lists what waits for the user: decisions organizations asked for and changes you proposed. Give the user the link. You can't answer for them.")]
    private async Task<CallToolResult> ListApprovalsAsync(CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var items = await GetAsync(http, "/owner/api/items", ct);
        var (_, ticket) = await PostAsync(http, "/owner/api/ticket", new { next = "/owner/approvals" }, ct);
        var url = Text(ticket, "url")!;
        var tasks = items["tasks"]!.AsArray();
        var proposals = items["proposals"]!.AsArray();
        var lines = tasks.Select(t => $"- {Text(t, "orgName")} asks {Text(t, "roleName")}: {Text(t, "taskName")} {t!["contextArgs"]?.ToJsonString()}")
            .Concat(proposals.Select(p => $"- {(Text(p, "orgId") is { Length: > 0 } id ? $"Change to {id}: " : "")}{Text(p, "title")}")).ToList();
        return Result(lines.Count == 0 ? "Nothing waits for the user." : $"{string.Join('\n', lines)}\nThe user decides here: {url}", new
        {
            decisions = tasks.Select(t => new { orgId = Text(t, "orgId"), role = Text(t, "roleName"), task = Text(t, "taskName"), details = t!["contextArgs"] }),
            changes = proposals.Select(p => new { orgId = Text(p, "orgId"), title = Text(p, "title"), points = p!["points"] }),
            approvalsUrl = url
        });
    }

    [Description("Answers a waiting decision in a draft, so you can test what happens next. Nothing in a draft is real. In a live organization only the user can answer.")]
    private async Task<CallToolResult> SimulateDecisionAsync(
        [Description("The draft's id.")] string org_id,
        [Description("The answer's fields, for example {\"approved\": true}.")] JsonElement response,
        [Description("Which decision, by task name. Needed only when several wait.")] string? task = null,
        [Description("Which role answers. Needed only when several roles were asked.")] string? role = null,
        CancellationToken ct = default)
    {
        using var http = await ConnectAsync(ct);
        var items = await GetAsync(http, "/owner/api/items", ct);
        var waiting = items["tasks"]!.AsArray().Where(t => Text(t, "orgId") == org_id).ToList();
        var matches = waiting.Where(t => (task ?? Text(t, "taskName")) == Text(t, "taskName") && (role ?? Text(t, "roleName")) == Text(t, "roleName")).ToList();
        if (matches.Count != 1)
            return Error(matches.Count == 0 ? "nothing_waiting" : "ambiguous", waiting.Count == 0
                ? $"No decision is waiting in '{org_id}'."
                : $"Name one of these with task and role: {string.Join("; ", waiting.Select(t => $"{Text(t, "taskName")} for {Text(t, "roleName")} {t!["contextArgs"]?.ToJsonString()}"))}.");
        var (status, body) = await PostAsync(http, $"/v1/orgs/{org_id}/role-tasks/{Text(matches[0], "taskId")}/respond", new { response, principal = "simulated" }, ct);
        return status == 200
            ? Result($"Answered {Text(matches[0], "taskName")} as {Text(matches[0], "roleName")}. Call get_status to see what happened next.", new { orgId = org_id, answered = Text(matches[0], "taskName") })
            : Relay(status, body);
    }

    // ---------------------------------------------------------------- map app

    [GeneratedRegex(@"^/(?:mission/discovery|v1/orgs|api/orgs/[A-Za-z0-9_-]+/topology|v1/orgs/[A-Za-z0-9_-]+/(?:flights|correlations|telemetry|role-tasks/pending|state|state/[^/?#]+/keys|state/[^/?#]+/[^/?#]+|memories/[^/?#]+))(?:\?[^#]*)?$")]
    private static partial Regex ReadablePath();

    [Description("Used by the map to read data. Use show_org instead.")]
    private async Task<CallToolResult> MissionReadAsync([Description("A Mission Control read path.")] string path, CancellationToken ct = default)
    {
        if (!ReadablePath().IsMatch(path) || path.Contains("..", StringComparison.Ordinal)) return Error("not_readable", "That path can't be read here.");
        using var http = await ConnectAsync(ct);
        using var reply = await http.GetAsync(path, ct);
        var text = await reply.Content.ReadAsStringAsync(ct);
        if (Encoding.UTF8.GetByteCount(text) > MaxReadBytes)
            return Result("Too large for the map.", new { status = 413, body = new { error = "This organization has too much data for the map. Open Mission Control instead." } });
        JsonNode? body;
        try { body = JsonNode.Parse(text); }
        catch (JsonException) { body = null; }
        return Result($"HTTP {(int)reply.StatusCode}", new { status = (int)reply.StatusCode, body });
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<HttpClient> ConnectAsync(CancellationToken ct)
    {
        var http = await host.ConnectAsync(ct);
        http.Timeout = TimeSpan.FromMinutes(2);
        return http;
    }

    private static string OrgPath(string orgId) => $"/desktop/orgs/{Uri.EscapeDataString(orgId)}";

    private static Task<(int Status, JsonObject Body)> PostAsync(HttpClient http, string path, object body, CancellationToken ct)
        => SendAsync(http, HttpMethod.Post, path, body, ct);

    private static async Task<(int Status, JsonObject Body)> SendAsync(HttpClient http, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var reply = await http.SendAsync(request, ct);
        var text = await reply.Content.ReadAsStringAsync(ct);
        try { return ((int)reply.StatusCode, JsonNode.Parse(text) as JsonObject ?? []); }
        catch (JsonException) { return ((int)reply.StatusCode, new JsonObject { ["error"] = $"The host answered HTTP {(int)reply.StatusCode}." }); }
    }

    private static async Task<JsonObject> GetAsync(HttpClient http, string path, CancellationToken ct)
    {
        var (status, body) = await SendAsync(http, HttpMethod.Get, path, null, ct);
        return status < 300 ? body : throw new InvalidOperationException(Text(body, "error") ?? $"The host answered HTTP {status}.");
    }

    /// <summary>Passes on the host's answer. Needing the user's consent is a normal outcome, not an error.</summary>
    private static CallToolResult Relay(int status, JsonObject body)
    {
        if (status == 200) return Result("Done.", body);
        if (status != 202) return Result(Text(body, "error") ?? $"The host answered HTTP {status}.", body, isError: true);
        var points = string.Concat(body["points"]!.AsArray().Select(p => $"\n- {Text(p, "text")}"));
        return Result($"{Text(body, "title")}: the user must approve this, and nothing has changed yet.{points}\nThe user decides here: {Text(body, "consentUrl")}", body);
    }

    private static CallToolResult Error(string code, string error) => Result(error, new { code, error }, isError: true);

    private static CallToolResult Result(string text, object structured, bool isError = false) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        StructuredContent = JsonSerializer.SerializeToElement(structured, Json),
        IsError = isError
    };

    private static string Fields(JsonNode? input) => input?["schema"]?["properties"] is JsonObject fields
        ? string.Join(", ", fields.Where(f => f.Key != McpGateway.IdempotencyArgument).Select(f => $"{f.Key}: {Text(f.Value, "type") ?? "value"}")) : "";

    private static string? Text(JsonNode? node, string name) => node?[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
    private static string Join(JsonArray items, Func<JsonNode?, string> select, string none) => items.Count == 0 ? none : string.Join(", ", items.Select(select));
    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

    [GeneratedRegex(@"\A---\n.*?\n---\n", RegexOptions.Singleline)]
    private static partial Regex FrontMatter();
}
