using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>Agent-level host endpoints the MCP tools need beyond the control plane: describe an org, send it work, follow it.</summary>
internal static class DesktopApi
{
    private const string Principal = "desktop";
    private const double MaxWaitSeconds = 55;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, DesktopProfile profile, Func<string, CancellationToken, Task<DesktopOrg?>> resolve, Func<string, string> link,
        Func<OrgDeploymentRecord, string> whyStopped)
    {
        async Task<(DesktopOrg? Org, IResult? Error)> FindAsync(string orgId, CancellationToken ct)
        {
            if (OrgIdValidator.IsValid(orgId))
            {
                if (await resolve(orgId, ct) is { } org) return (org, null);
                if (await profile.Registry.GetAsync(orgId, ct) is { IsStopped: true } stopped)
                    return (null, Results.Json(new { ok = false, code = stopped.Status, status = stopped.Status, orgName = stopped.OrgName, error = whyStopped(stopped) }, statusCode: 409));
            }
            return (null, Results.Json(new { ok = false, code = "unknown_org", error = $"There is no organization '{orgId}'." }, statusCode: 404));
        }

        app.MapGet("/desktop/orgs/{orgId}", async (string orgId, CancellationToken ct) =>
        {
            var (org, error) = await FindAsync(orgId, ct);
            if (org is null) return error!;
            var record = org.Record;
            var spec = org.Engine.ActiveBundle.Spec;
            var bindings = string.IsNullOrWhiteSpace(record.BindingsToml) ? null : profile.ParseDeployedBindings(record.BindingsToml);
            var unconnected = ConsentSummary.Unconnected(spec, bindings);
            var waiting = org.RoleTasks is null ? [] : await org.RoleTasks.ListAsync(ct);
            return Results.Json(new
            {
                record.OrgId, record.OrgName, record.Generation, record.Status, mode = record.ToolMode ?? OrgDeploymentRecord.DraftMode, record.UpdatedAt,
                source = record.RawAorgSource, bindings = record.BindingsToml,
                inputs = McpGateway.VerifiedInputs(spec).Select(i => new { i.Route.Sender, i.Route.Message, i.Route.Target, schema = i.Schema }),
                tools = spec.Tools.Select(t => new
                {
                    t.Name, operations = t.Ops, irreversible = t.Effect == EffectKind.ExternalIrreversible, connected = !unconnected.Contains(t.Name)
                }),
                connections = await profile.OwnerOf(record.OrgId).Connections.DescribeAsync(record, spec, ct),
                events = profile.Events?.Describe(record),
                connectionsUrl = link(DesktopConnections.Page),
                roles = spec.Roles.Select(r => r.Name),
                agents = spec.Agents.Select(a => new { a.Name, a.ModelTier }),
                waitingForOwner = waiting.Where(t => !t.Resolving).Select(t => new { t.RoleName, t.TaskName, t.Schema?.Prompt, t.ContextArgs, t.RequestedAt, t.ExpiresAt }),
                failing = (await FailingWork.FindAsync(org.Engine, ct)).Select(w => new { w.Effect, w.Stopped, w.Since, count = w.Batches.Count }),
                delayedUrl = link(DelayedWork.Page),
                activity = org.Engine.FlightLog.TakeLast(12).Select(f => new { f.Timestamp, f.Principal, f.EventKind, f.Detail }),
                sent = await OutputFeed.LatelyAsync(org, ct),
                missionUrl = link($"/mission/#map?org={Uri.EscapeDataString(record.OrgId)}"),
                approvalsUrl = link("/owner/approvals")
            }, Json);
        });

        OutputFeed.Map(app, profile, FindAsync);

        app.MapPost("/desktop/orgs/{orgId}/work", async (string orgId, HttpContext ctx, CancellationToken ct) =>
        {
            var (org, error) = await FindAsync(orgId, ct);
            if (org is null) return error!;
            if (org.Record.Status != "active")
                return Results.Json(new { status = "rejected", code = "paused", error = $"{org.Record.OrgName} is paused." }, statusCode: 409);
            JsonNode? sent;
            try { sent = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct); }
            catch (JsonException) { sent = null; }
            if (sent is not JsonObject body || body["payload"] is not JsonObject payload)
                return Results.Json(new { status = "rejected", code = "invalid_arguments", error = "Send 'message' and an object 'payload'." }, statusCode: 400);

            var spec = org.Engine.ActiveBundle.Spec;
            var routes = McpGateway.VerifiedInputs(spec).Select(i => i.Route).ToList();
            var matches = routes.Where(r => r.Message == body.Text("message") && (body.Text("sender") ?? r.Sender) == r.Sender && (body.Text("target") ?? r.Target) == r.Target).ToList();
            if (matches.Count != 1)
                return Results.Json(new
                {
                    status = "rejected", code = matches.Count == 0 ? "unknown_route" : "ambiguous_route",
                    error = matches.Count == 0 ? "This organization doesn't accept that message." : "More than one route accepts that message. Name the sender and target.",
                    accepts = routes.Select(r => new { r.Sender, r.Message, r.Target })
                }, Json, statusCode: 400);

            var arguments = (JsonObject)payload.DeepClone();
            if (body.Text("idempotencyKey") is { } key) arguments[McpGateway.IdempotencyArgument] = key;
            var gateway = Gateway(app, profile, org, Wait(body["waitSec"]));
            var result = await gateway.InvokeAsync(McpGateway.RouteName(matches[0].Sender, matches[0].Message, matches[0].Target), arguments, Principal, ct);
            return result is null ? Results.Empty : Results.Json(result["structuredContent"]);
        });

        app.MapGet("/desktop/orgs/{orgId}/work/{receiptId}", async (string orgId, string receiptId, HttpContext ctx, CancellationToken ct) =>
        {
            var (org, error) = await FindAsync(orgId, ct);
            if (org is null) return error!;
            var wait = double.TryParse(ctx.Request.Query["wait"], System.Globalization.CultureInfo.InvariantCulture, out var w) ? w : 0;
            var result = await Gateway(app, profile, org, 0).FollowAsync(receiptId, Math.Clamp(wait, 0, MaxWaitSeconds), Principal, ct);
            return Results.Json(result["structuredContent"]);
        });
    }

    private static double Wait(JsonNode? value) => value is JsonValue v && v.TryGetValue<double>(out var w) && double.IsFinite(w) ? Math.Clamp(w, 0, MaxWaitSeconds) : 15;

    internal static McpGateway Gateway(WebApplication app, DesktopProfile profile, DesktopOrg org, double waitSeconds)
    {
        var spec = org.Engine.ActiveBundle.Spec;
        return McpGateway.Create(McpGateway.ForVerifiedInputs(spec, waitSeconds), () => org.Engine.ActiveBundle.Spec, org.Inbox,
            new ServerSecurityPolicy(profile.HostBindings.Server), "127.0.0.1",
            async (correlationId, rootEnvelopeId, ct) => org.RoleTasks is null ? [] : (await org.RoleTasks.ListAsync(ct))
                .Where(t => t.CorrelationId == correlationId && t.RootEnvelopeId == rootEnvelopeId)
                .Select(t => new McpPendingRoleTask(t.RoleName, t.TaskName, t.RequestedAt, t.ExpiresAt)).ToList(),
            app.Logger)!;
    }
}
