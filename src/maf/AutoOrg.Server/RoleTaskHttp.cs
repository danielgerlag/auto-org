using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>Where an org's role tasks wait. At most one of the channels is in use, depending on `role_task_mode`.</summary>
internal sealed record RoleTaskChannels
{
    /// <summary>Holds the caller's own request open until somebody decides.</summary>
    public InteractiveRoleTaskBroker Interactive { get; init; } = new() { InteractiveMode = false };
    public DeferredRoleTaskInbox? Deferred { get; init; }
    public WebhookRoleTaskBroker? Webhook { get; init; }
    /// <summary>Verifies signed decisions. Without it, a decision needs the host's own credentials.</summary>
    public SignedRoleTaskVerifier? Verifier { get; init; }
    /// <summary>Orleans: takes a decision to the grain that waits for it, instead of to this process's engine.</summary>
    public OrleansRoleTaskGateway? Grains { get; init; }

    /// <summary>What one ingress request is still waiting for.</summary>
    public async Task<IReadOnlyList<McpPendingRoleTask>> WaitingForAsync(string correlationId, string rootEnvelopeId, CancellationToken ct)
    {
        var waiting = new List<McpPendingRoleTask>();
        if (Webhook is not null)
            waiting.AddRange(Webhook.ListPending().Where(t => t.CorrelationId == correlationId && t.RootEnvelopeId == rootEnvelopeId)
                .Select(t => new McpPendingRoleTask(t.RoleName, t.TaskName, null, t.ExpiresAt)));
        if (Deferred is not null)
            waiting.AddRange((await Deferred.ListAsync(ct).ConfigureAwait(false)).Where(t => t.CorrelationId == correlationId && t.RootEnvelopeId == rootEnvelopeId)
                .Select(t => new McpPendingRoleTask(t.RoleName, t.TaskName, t.RequestedAt, t.ExpiresAt)));
        waiting.AddRange(Interactive.GetPending().Where(t => t.CorrelationId == correlationId && t.RootEnvelopeId == rootEnvelopeId)
            .Select(t => new McpPendingRoleTask(t.RoleName, t.TaskName, t.RequestedAt, null)));
        return waiting;
    }
}

/// <summary>
/// The role tasks that wait for a decision, and the decisions. A decision is authorized by the task it is for: by a signature
/// over that task, by a JWT with the task's role, or, when the host has neither, by the admin key or a loopback bind.
/// </summary>
internal static class RoleTaskHttp
{
    /// <param name="withCallback">Maps the address that webhook receivers answer to.</param>
    public static void MapEndpoints(OrgRoutes routes, string podIp, bool withCallback = true)
    {
        routes.MapRead("/role-tasks/pending", async (ctx, org) =>
        {
            var tasks = org.RoleTasks;
            try
            {
                var (limit, offset) = Page(ctx);
                var (pending, total) = await ListAsync(org, offset, limit, ctx.RequestAborted);
                if (tasks.Webhook is not null)
                    return Results.Json(org.Body(("mode", "webhook"), ("pending", pending), ("total", total), ("limit", limit), ("offset", offset)));
                var interactive = tasks.Deferred is null && tasks.Interactive.InteractiveMode;
                return Results.Json(org.Body(("mode", interactive ? "interactive" : "deferred"), ("interactive", interactive), ("pending", pending), ("total", total), ("limit", limit), ("offset", offset)));
            }
            catch (Exception ex) when (tasks.Grains is not null && OrleansRoleTaskHttpErrors.IsTransientOrleansFailure(ex))
            {
                return OrleansRoleTaskHttpErrors.ServiceUnavailable(ctx, forRespond: false, ex);
            }
        });

        routes.App.MapPost(routes.Prefix + "/role-tasks/{taskId}/respond", (string taskId, HttpContext ctx) =>
            WithDecisionAsync(ctx, routes, (org, decision) => RespondAsync(ctx, org, taskId, decision, routes.Security, podIp)));

        if (withCallback)
            routes.App.MapPost(routes.Prefix + "/role-tasks/callback", (Delegate)((HttpContext ctx) => WithDecisionAsync(ctx, routes, (org, decision) =>
                Task.FromResult(org.RoleTasks.Webhook is not null
                    ? SubmitSigned(org, null, decision)
                    : Unresolved(StatusCodes.Status400BadRequest, "Webhook role task broker is not enabled for this org.")))));
    }

    /// <summary>The role tasks of every org on the host.</summary>
    public static void MapAll(WebApplication app, ServerSecurityPolicy security, Func<IEnumerable<ServedOrg>> orgs)
        => app.MapRead(security, "/v1/role-tasks/pending", async ctx =>
        {
            var (limit, offset) = Page(ctx);
            var pending = new List<object>();
            var total = 0;
            foreach (var org in orgs().OrderBy(o => o.OrgId, StringComparer.Ordinal))
            {
                var (rows, count) = await ListAsync(org, Math.Max(0, offset - total), limit - pending.Count, ctx.RequestAborted);
                foreach (var task in rows)
                    pending.Add(org.Body([.. task.Select(field => (field.Key, field.Value))]));
                total += count;
            }
            return Results.Json(new { pending, total, limit, offset });
        });

    private static (int Limit, int Offset) Page(HttpContext ctx) => (
        int.TryParse(ctx.Request.Query["limit"], out var limit) ? Math.Clamp(limit, 1, 500) : 100,
        int.TryParse(ctx.Request.Query["offset"], out var offset) ? Math.Max(0, offset) : 0);

    private static async Task<(List<Dictionary<string, object?>> Rows, int Total)> ListAsync(ServedOrg org, int offset, int limit, CancellationToken ct)
    {
        (List<Dictionary<string, object?>>, int) Slice<T>(IReadOnlyList<T> rows, Func<T, Dictionary<string, object?>> view)
            => (rows.Skip(offset).Take(limit).Select(view).ToList(), rows.Count);

        static Dictionary<string, object?> View(string taskId, string correlationId, string actorName, string? actorKey, string roleName, string taskName,
            string boundHash, object? contextArgs, object? schema, object? actorStateSnapshot, params (string Name, object? Value)[] more)
        {
            var view = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["taskId"] = taskId, ["correlationId"] = correlationId, ["actorName"] = actorName, ["actorKey"] = actorKey, ["roleName"] = roleName, ["taskName"] = taskName,
                ["boundHash"] = boundHash, ["contextArgs"] = contextArgs, ["schema"] = schema, ["actorStateSnapshot"] = actorStateSnapshot
            };
            foreach (var (name, value) in more) view[name] = value;
            return view;
        }

        if (org.RoleTasks.Webhook is { } webhook)
            return Slice(webhook.ListPending().OrderBy(t => t.GateId, StringComparer.Ordinal).ToArray(), t => View(t.GateId, t.CorrelationId, t.ActorName, t.ActorKey, t.RoleName, t.TaskName, t.BoundHash,
                t.ContextArgs, t.Schema, t.ActorStateSnapshot, ("expiresAt", t.ExpiresAt)));
        if (org.RoleTasks.Deferred is { } deferred)
        {
            var page = await deferred.PageAsync(offset, limit, ct);
            return (page.Rows.Select(t => View(t.TaskId, t.CorrelationId, t.ActorName, t.ActorKey, t.RoleName, t.TaskName, t.BoundHash,
                t.ContextArgs, t.Schema, t.ActorStateSnapshot, ("requestedAt", t.RequestedAt), ("expiresAt", t.ExpiresAt), ("resolving", t.Resolving))).ToList(), page.Total);
        }
        return Slice(org.RoleTasks.Interactive.GetPending(), t => View(t.TaskId, t.CorrelationId, t.ActorName, t.ActorKey, t.RoleName, t.TaskName, t.BoundHash,
            t.ContextArgs, t.Schema, t.ActorStateSnapshot, ("requestedAt", t.RequestedAt), ("rootEnvelopeId", t.RootEnvelopeId)));
    }

    private sealed record Decision(JsonObject Body, string Principal, string? Reason, string Signature);

    private static async Task<IResult> WithDecisionAsync(HttpContext ctx, OrgRoutes routes, Func<ServedOrg, Decision, Task<IResult>> handle)
    {
        var rawBody = await ctx.ReadBodyAsync();
        var (org, refusal) = await routes.FindAsync(ctx);
        if (org is null) return Unresolved(refusal!.Status, refusal.Error);
        if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var body, out var parseError))
            return Unresolved(StatusCodes.Status400BadRequest, parseError);
        foreach (var field in new[] { "reason", "principal", "principalId", "signatureHex", "responseSha256" })
            if (body![field] is { } node && (node is not JsonValue value || !value.TryGetValue<string>(out _)))
                return Unresolved(StatusCodes.Status400BadRequest, $"{field} must be a string.");
        return await handle(org, new Decision(body!, Text("principal") ?? Text("principalId") ?? "operator@local", body!["reason"]?.GetValue<string>(), Text("signatureHex") ?? ""));

        string? Text(string name) => body![name]?.GetValue<string>() is { Length: > 0 } text ? text : null;
    }

    private static async Task<IResult> RespondAsync(
        HttpContext ctx, ServedOrg org, string taskId, Decision decision, ServerSecurityPolicy security, string podIp)
    {
        var tasks = org.RoleTasks;
        if (tasks.Webhook is not null) return SubmitSigned(org, taskId, decision);
        if (string.IsNullOrWhiteSpace(taskId)) return Unresolved(StatusCodes.Status400BadRequest, "Missing taskId.");
        if (tasks.Verifier is null && security.UnsignedRoleTaskFailure(ctx) is { } denied) return denied;

        var waiting = tasks.Interactive.GetPending().FirstOrDefault(t => t.TaskId == taskId);
        if (waiting is not null) return Resolve(ctx, org, waiting, decision, security, podIp);
        if (tasks.Deferred is not { } deferred) return Unresolved(StatusCodes.Status404NotFound, "Pending role task not found.");

        var response = RoleTaskResponseBinding.ReadResponseObject(decision.Body);
        var expiresAt = RoleTaskResponseBinding.ExpiresAt(decision.Body);
        if (tasks.Grains is not { } grains)
            return await deferred.RespondAsync(org.Engine, taskId, response, decision.Principal, decision.Reason, decision.Signature, expiresAt,
                tasks.Verifier, security, ctx, podIp, ctx.RequestAborted);
        try
        {
            return await deferred.RespondAsync(org.Spec, grains.SubmitResponseAsync, taskId, response, decision.Principal, decision.Reason, decision.Signature, expiresAt,
                tasks.Verifier, security, ctx, podIp, ctx.RequestAborted);
        }
        catch (Exception ex) when (OrleansRoleTaskHttpErrors.IsTransientOrleansFailure(ex))
        {
            return OrleansRoleTaskHttpErrors.ServiceUnavailable(ctx, forRespond: true, ex);
        }
    }

    /// <summary>Decides a task whose request is still open in this process.</summary>
    private static IResult Resolve(
        HttpContext ctx, ServedOrg org, PendingUiRoleTask task, Decision decision, ServerSecurityPolicy security, string podIp)
    {
        var spec = org.Spec;
        var declaration = spec.RoleTaskDecls.FirstOrDefault(t => t.Name == task.TaskName);
        if (declaration is null)
            return Unresolved(StatusCodes.Status400BadRequest, $"Unknown task '{task.TaskName}'.");
        if (!RoleTaskCodec.TryValidateResponse(spec, declaration, RoleTaskResponseBinding.ReadResponseObject(decision.Body), out var response, out var invalid))
            return Unresolved(StatusCodes.Status400BadRequest, invalid);
        var responseSha = RoleTaskCodec.ComputeResponseSha256(declaration, response);
        var suppliedSha = decision.Body["responseSha256"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(suppliedSha) && !string.Equals(suppliedSha, responseSha, StringComparison.OrdinalIgnoreCase))
            return Unresolved(StatusCodes.Status400BadRequest, "Response payload does not match responseSha256.");

        var principal = decision.Principal;
        if (security.JwtEnabled && ctx.User.Identity?.IsAuthenticated == true && string.IsNullOrWhiteSpace(decision.Signature))
        {
            if (!security.TryAuthorizeJwtRoleTask(ctx, task.RoleName, out principal, out var notAllowed))
                return Unresolved(StatusCodes.Status403Forbidden, notAllowed);
        }
        else if (org.RoleTasks.Verifier is { } verifier)
        {
            var signed = new SignedRoleTaskResponse(
                task.CorrelationId, task.ActorName, task.ActorKey, task.RoleName, task.TaskName, task.BoundHash, task.TaskId,
                principal, response, responseSha, RoleTaskResponseBinding.ExpiresAt(decision.Body), decision.Signature, decision.Reason);
            if (!verifier.TryAccept(signed, out var error, out var reused))
                return Unresolved(reused ? StatusCodes.Status409Conflict : StatusCodes.Status403Forbidden, error);
        }
        else if (security.JwtEnabled)
        {
            return Unresolved(StatusCodes.Status401Unauthorized, "Bearer JWT authentication is required to respond to role tasks.");
        }

        return org.RoleTasks.Interactive.TryResolve(task.TaskId, response, principal, decision.Reason)
            ? Results.Json(new { resolved = true, applied = true, taskId = task.TaskId, response, ingressPod = podIp })
            : Results.NotFound(new { resolved = false, applied = false });
    }

    private static IResult SubmitSigned(ServedOrg org, string? taskId, Decision decision)
        => WebhookRoleTaskResponses.SubmitWebhookResponse(
            org.RoleTasks.Webhook!, org.Spec, taskId, decision.Body, decision.Principal, decision.Reason, decision.Signature);

    private static IResult Unresolved(int status, string? error) => Results.Json(new { resolved = false, error }, statusCode: status);
}
