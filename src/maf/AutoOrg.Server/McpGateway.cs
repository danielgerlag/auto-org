using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>A role task the workflow is parked on. Only who must act is disclosed; never the task context or a way to answer it.</summary>
internal sealed record McpPendingRoleTask(string Role, string Task, DateTimeOffset? RequestedAt, DateTimeOffset? ExpiresAt);

/// <summary>
/// Inbound MCP service (`[mcp_server]`, `docs/server.md` section 9): a stateless Streamable HTTP endpoint at <c>POST /mcp</c>
/// that lists each explicitly configured, verified external route as a typed MCP tool and runs every call through the same
/// durable-inbox ingress path as <c>POST /v1/ingress/{target}/{msgType}</c>: the spoof guard, the target check, route ACL
/// preflight, idempotent admission, lanes, contracts and role tasks. The sender of each tool is fixed by configuration, so a
/// client can neither pick another identity nor reach raw tools, arbitrary actor messages or role-task responses.
/// </summary>
internal sealed class McpGateway
{
    public const string Route = "/mcp";
    public const string StatusToolName = "autoorg_workflow_status";
    public const string IdempotencyArgument = "idempotency_key";
    /// <summary>Envelope ids minted by the gateway. Only a naming convention: provenance is <see cref="Attribution"/>.</summary>
    public const string EnvelopePrefix = "mcp_";
    /// <summary>Prefix of the durable admission attribution (<see cref="InboxAdmissionInfo.Authenticated"/>) of MCP calls.</summary>
    public const string AttributionPrefix = "mcp:";
    public static readonly string[] SupportedProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private const int MaxIdempotencyKeyLength = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly McpServerBindingEntry _binding;
    private readonly Func<OrgSpec> _spec;
    private readonly IngressInbox _inbox;
    private readonly ServerSecurityPolicy _security;
    private readonly string _ingressPod;
    private readonly Func<string, string, CancellationToken, Task<IReadOnlyList<McpPendingRoleTask>>>? _roleTasks;
    private readonly ILogger? _logger;

    private McpGateway(McpServerBindingEntry binding, Func<OrgSpec> spec, IngressInbox inbox, ServerSecurityPolicy security, string ingressPod,
        Func<string, string, CancellationToken, Task<IReadOnlyList<McpPendingRoleTask>>>? roleTasks, ILogger? logger)
    {
        _binding = binding;
        _spec = spec;
        _inbox = inbox;
        _security = security;
        _ingressPod = ingressPod;
        _roleTasks = roleTasks;
        _logger = logger;
    }

    public static McpGateway? Create(
        McpServerBindingEntry? binding,
        Func<OrgSpec> spec,
        IngressInbox? inbox,
        ServerSecurityPolicy security,
        string ingressPod,
        Func<string, string, CancellationToken, Task<IReadOnlyList<McpPendingRoleTask>>>? roleTasks,
        ILogger? logger = null)
    {
        if (binding is null || !binding.Enabled) return null;
        ArgumentNullException.ThrowIfNull(inbox);
        return new McpGateway(binding, spec, inbox, security, ingressPod, roleTasks, logger);
    }

    public static void Validate(McpServerBindingEntry binding, ServerBindingEntry? server, OrgSpec spec,
        bool inboxEnabled, ServerSecurityPolicy security, string? clusterSecret)
    {
        if (binding.ToolMap.Count == 0)
            throw new InvalidOperationException("[mcp_server] exposes no tools. Add a [mcp_server.tools.<name>] section with target, message and sender, or set enabled = false.");
        if (!inboxEnabled)
            throw new InvalidOperationException("[mcp_server] needs the durable ingress inbox (receipts, dedup and follow-up). Remove [ingress] inbox = \"off\" or use an [actors] backend with an inbox store.");

        if (binding.Token is { } token)
        {
            if (token.Contains("${", StringComparison.Ordinal))
                throw new InvalidOperationException("[mcp_server].token references an environment variable that is not set.");
            if (token.Length < 16)
                throw new InvalidOperationException("[mcp_server].token must be at least 16 characters.");
            foreach (var (key, other) in new[]
            {
                ("admin_api_key", server?.AdminApiKey), ("ingress_hmac_secret", server?.IngressHmacSecret),
                ("jwt_hmac_secret", server?.JwtHmacSecret), ("role_task_hmac_secret", server?.RoleTaskHmacSecret),
                ("egress_hmac_secret", server?.EgressHmacSecret)
            })
                if (!string.IsNullOrEmpty(other) && string.Equals(token, other, StringComparison.Ordinal))
                    throw new InvalidOperationException($"[mcp_server].token must not reuse [server].{key}; give MCP clients their own credential.");
            if (token == clusterSecret)
                throw new InvalidOperationException("[mcp_server].token must not reuse the cluster secret.");
        }
        if (binding.JwtRole is not null && !security.JwtEnabled)
            throw new InvalidOperationException("[mcp_server].jwt_role needs a JWT issuer ([server] oidc_authority or jwt_hmac_secret).");
        if (binding.Token is null && binding.JwtRole is null)
        {
            if (security.IngressAuthRequired || security.ReadAuthRequired)
                throw new InvalidOperationException("[mcp_server] needs token or jwt_role when the server requires ingress signatures or read credentials; MCP must not be an unauthenticated way around them.");
            if (!security.LoopbackListenersOnly)
                throw new InvalidOperationException("[mcp_server] needs token or jwt_role unless every listener is bound to localhost.");
            Console.Error.WriteLine("[aorg-server] WARNING: [mcp_server] has no token or jwt_role; /mcp is unauthenticated (allowed because the server is bound to loopback).");
        }

        var errors = new List<string>();
        foreach (var (name, entry) in binding.ToolMap)
            if (!TryResolve(spec, name, entry, out _, out var error))
                errors.Add(error);
        if (errors.Count > 0)
            throw new InvalidOperationException("[mcp_server] tool validation failed:\n" + string.Join("\n", errors.Select(e => "  " + e)));
    }

    private sealed record ResolvedTool(string Name, McpServerToolEntry Entry, MsgDecl Message, JsonObject InputSchema);

    /// <summary>
    /// A tool is exposable only when its route is an `input sender: message -> target` of a `verify` block and passes the
    /// same external-ingress checks as HTTP. Re-run per request, so a hot reload that drops the route also drops the tool.
    /// </summary>
    private static bool TryResolve(OrgSpec spec, string name, McpServerToolEntry entry, out ResolvedTool? tool, out string error)
    {
        tool = null;
        var where = $"[mcp_server.tools.{name}]";
        var route = $"`{entry.Sender}: {entry.Message} -> {entry.Target}`";
        if (string.Equals(name, StatusToolName, StringComparison.Ordinal))
        {
            error = $"{where}: '{StatusToolName}' is reserved for following receipts.";
            return false;
        }
        var msg = spec.Messages.FirstOrDefault(m => string.Equals(m.Name, entry.Message, StringComparison.Ordinal));
        if (msg is null)
        {
            error = $"{where}: message '{entry.Message}' is not declared in org '{spec.Name}'.";
            return false;
        }
        if (!ExternalIngressGuard.Validate(spec, entry.Sender, entry.Message, out var guardErr)
            || !ExternalIngressGuard.ValidateTarget(spec, entry.Target, out guardErr)
            || !ExternalIngressGuard.ValidateRoute(spec, entry.Target, entry.Sender, entry.Message, out guardErr))
        {
            error = $"{where}: route {route} is not a permitted external route: {guardErr}";
            return false;
        }
        if (!spec.Verifications.Any(v => (v.Invariants.Count > 0 || v.Temporals.Count > 0 || v.EffectList.Count > 0 || v.HasMonitors)
            && v.ExternalEmits.Any(e =>
                string.Equals(e.ExternalName, entry.Sender, StringComparison.Ordinal)
                && string.Equals(e.MsgType, entry.Message, StringComparison.Ordinal)
                && string.Equals(e.TargetActor, entry.Target, StringComparison.Ordinal))))
        {
            error = $"{where}: route {route} is not an `input` of any `verify` block with a checked property. Only verified external routes can be exposed.";
            return false;
        }
        if (OrgFile.HasFileFields(msg))
        {
            error = $"{where}: message '{msg.Name}' has File fields; send it with multipart HTTP ingress instead.";
            return false;
        }
        if (msg.Fields.Any(f => string.Equals(f.Name, IdempotencyArgument, StringComparison.Ordinal)))
        {
            error = $"{where}: message '{msg.Name}' declares a field named '{IdempotencyArgument}', which MCP reserves.";
            return false;
        }

        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        var schema = ServerOpenApi.BuildMessageSchema(msg, enums);
        schema["properties"]!.AsObject()[IdempotencyArgument] = new JsonObject
        {
            ["type"] = "string",
            ["minLength"] = 1,
            ["maxLength"] = MaxIdempotencyKeyLength,
            ["description"] = "Optional. Reuse the same key when retrying the same request so it is applied at most once."
        };
        tool = new ResolvedTool(name, entry, msg, schema);
        error = "";
        return true;
    }

    /// <summary>Exposes every checked `input` route of <paramref name="spec"/>, for a host that has no hand-written tool list.</summary>
    public static McpServerBindingEntry ForVerifiedInputs(OrgSpec spec, double waitSeconds = 0)
    {
        var tools = new Dictionary<string, McpServerToolEntry>(StringComparer.Ordinal);
        foreach (var route in spec.Verifications.SelectMany(v => v.ExternalEmits))
        {
            var name = RouteName(route.ExternalName, route.MsgType, route.TargetActor);
            var entry = new McpServerToolEntry(route.TargetActor, route.MsgType, route.ExternalName);
            if (TryResolve(spec, name, entry, out _, out _)) tools[name] = entry;
        }
        return new McpServerBindingEntry(WaitSeconds: waitSeconds, Tools: tools);
    }

    public static string RouteName(string sender, string message, string target) => $"{sender}: {message} -> {target}";

    /// <summary>The routes of <see cref="ForVerifiedInputs"/> with the JSON Schema of each message.</summary>
    public static IReadOnlyList<(McpServerToolEntry Route, JsonObject Schema)> VerifiedInputs(OrgSpec spec)
        => ForVerifiedInputs(spec).ToolMap
            .Select(t => TryResolve(spec, t.Key, t.Value, out var tool, out _) ? (t.Value, Schema: tool!.InputSchema) : (t.Value, Schema: null!))
            .Where(t => t.Schema is not null).ToList();

    /// <summary>Why each `input` that nobody outside can send is refused, by route.</summary>
    public static IReadOnlyList<(ExternalEmitSpec Input, string Reason)> UnsendableInputs(OrgSpec spec)
        => spec.Verifications.SelectMany(v => v.ExternalEmits).Distinct()
            .Select(i => (i, TryResolve(spec, "input", new McpServerToolEntry(i.TargetActor, i.MsgType, i.ExternalName), out _, out var error) ? "" : error))
            .Where(r => r.Item2.Length > 0).ToList();

    /// <summary>Runs one exposed route for a host that speaks its own protocol to the caller. Null when the caller is gone.</summary>
    public async Task<JsonObject?> InvokeAsync(string name, JsonObject arguments, string principal, CancellationToken ct)
        => CurrentTools().FirstOrDefault(t => t.Name == name) is { } tool
            ? await CallAsync(tool, arguments, principal, headerKey: null, ct).ConfigureAwait(false)
            : ToolError("unknown_route", $"'{name}' is not a checked input of this organization.");

    public Task<JsonObject> FollowAsync(string receiptId, double waitSeconds, string principal, CancellationToken ct)
        => StatusAsync(new JsonObject { ["receipt_id"] = receiptId, ["wait_sec"] = waitSeconds }, principal, ct);

    private IReadOnlyList<ResolvedTool> CurrentTools()
    {
        var spec = _spec();
        var tools = new List<ResolvedTool>();
        foreach (var (name, entry) in _binding.ToolMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (TryResolve(spec, name, entry, out var tool, out _))
                tools.Add(tool!);
        return tools;
    }

    public void Map(WebApplication app)
    {
        // Cast so the IResult is executed (a bare HttpContext -> Task<IResult> binds as a RequestDelegate and is dropped).
        app.MapPost(Route, (Delegate)((HttpContext ctx) => HandlePostAsync(ctx)));
        // Stateless: no server-initiated SSE stream and no sessions to delete.
        app.MapMethods(Route, ["GET", "DELETE", "PUT", "PATCH"], (HttpContext ctx) =>
        {
            ctx.Response.Headers.Allow = "POST";
            return Results.Json(new { ok = false, error = "This MCP endpoint is stateless; send JSON-RPC requests with POST." }, statusCode: 405);
        });
    }

    private async Task<IResult> HandlePostAsync(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.FirstOrDefault();
        if (!string.IsNullOrEmpty(origin)
            && !(_binding.AllowedOrigins ?? []).Contains(origin, StringComparer.OrdinalIgnoreCase))
            return RpcError(null, -32000, "Origin not allowed.", 403);

        var principal = Authenticate(ctx);
        if (principal is null)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            return RpcError(null, -32001, "Unauthorized. Send Authorization: Bearer <[mcp_server] token> or a JWT with the configured role.", 401);
        }

        var version = ctx.Request.Headers["MCP-Protocol-Version"].FirstOrDefault();
        if (!string.IsNullOrEmpty(version) && !SupportedProtocolVersions.Contains(version, StringComparer.Ordinal))
            return RpcError(null, -32600, $"Unsupported MCP-Protocol-Version '{version}'. Supported: {string.Join(", ", SupportedProtocolVersions)}.", 400);
        var accept = ctx.Request.Headers.Accept.ToString();
        if (!string.IsNullOrWhiteSpace(accept)
            && !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("application/*", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("*/*", StringComparison.Ordinal))
            return RpcError(null, -32600, "Accept must allow application/json.", 406);
        if (!ctx.Request.HasJsonContentType())
            return RpcError(null, -32600, "Content-Type must be application/json.", 415);

        var (tooLarge, raw) = await ServerSecurityPolicy.TryReadBoundedBodyAsync(ctx, ctx.RequestAborted).ConfigureAwait(false);
        if (tooLarge)
            return RpcError(null, -32600, $"Request body exceeds {ServerSecurityPolicy.MaxIngressBodyBytes} bytes.", 413);

        JsonNode? node;
        try { node = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { return RpcError(null, -32700, "Parse error.", 400); }
        if (node is JsonArray)
            return RpcError(null, -32600, "JSON-RPC batches are not supported; send one request per POST.", 400);
        if (node is not JsonObject request || request["jsonrpc"]?.GetValueKind() != JsonValueKind.String
            || request["jsonrpc"]!.GetValue<string>() != "2.0")
            return RpcError(null, -32600, "Invalid JSON-RPC 2.0 request.", 400);

        var id = request["id"]?.DeepClone();
        var method = request["method"] is JsonValue m && m.TryGetValue<string>(out var ms) ? ms : null;
        if (id is null || id.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number))
        {
            // Notifications (e.g. notifications/initialized) and client responses need no answer.
            return request.ContainsKey("id") && method is not null
                ? RpcError(null, -32600, "JSON-RPC id must be a string or number.", 400)
                : Results.StatusCode(StatusCodes.Status202Accepted);
        }
        if (method is null)
            return RpcError(id, -32600, "Missing method.", 400);
        var parameters = request["params"] as JsonObject;

        switch (method)
        {
            case "initialize":
                return RpcResult(id, Initialize(parameters));
            case "ping":
                return RpcResult(id, new JsonObject());
            case "tools/list":
                return RpcResult(id, ListTools());
            case "tools/call":
                var name = parameters?["name"] is JsonValue n && n.TryGetValue<string>(out var ns) ? ns : null;
                if (string.IsNullOrEmpty(name))
                    return RpcError(id, -32602, "tools/call needs params.name.");
                if (parameters!["arguments"] is { } args && args is not JsonObject)
                    return RpcError(id, -32602, "tools/call params.arguments must be an object.");
                var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();
                if (name == StatusToolName)
                    return RpcResult(id, await StatusAsync(arguments, principal, ctx.RequestAborted).ConfigureAwait(false));
                var tool = CurrentTools().FirstOrDefault(t => t.Name == name);
                if (tool is null)
                    return RpcError(id, -32602, $"Unknown tool '{name}'.");
                var result = await CallAsync(tool, arguments, principal, ctx.Request.Headers["Idempotency-Key"].FirstOrDefault(), ctx.RequestAborted).ConfigureAwait(false);
                return result is null ? Results.Empty : RpcResult(id, result);
            default:
                return RpcError(id, -32601, $"Method '{method}' is not supported.");
        }
    }

    private string? Authenticate(HttpContext ctx)
    {
        if (_binding.Token is null && _binding.JwtRole is null)
            return "local";
        if (_binding.Token is { } token)
        {
            var auth = ctx.Request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                && ServerSecurityPolicy.FixedTimeEquals(auth["Bearer ".Length..].Trim(), token))
                return "token:" + Hash("autoorg.mcp_token.v1", token);
        }
        if (_binding.JwtRole is { } role && _security.JwtPrincipalWithRole(ctx, role) is { } sub)
            return "jwt:" + sub;
        return null;
    }

    private JsonObject Initialize(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var spec = _spec();
        var instructions = _binding.Instructions
            ?? $"Tools of the verified AutoOrg org '{spec.Name}'. Each tool submits one message through the org's ingress pipeline "
               + "(ACLs, contracts, role tasks). If a call returns status 'pending' or 'awaiting_role_task', follow it with "
               + $"{StatusToolName} and the returned receipt_id.";
        return new JsonObject
        {
            ["protocolVersion"] = requested is not null && SupportedProtocolVersions.Contains(requested, StringComparer.Ordinal)
                ? requested : SupportedProtocolVersions[0],
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = $"aorg-{spec.Name}", ["title"] = $"{spec.Name} (AutoOrg)", ["version"] = spec.Version },
            ["instructions"] = instructions
        };
    }

    private JsonObject ListTools()
    {
        var tools = new JsonArray();
        var orgName = _spec().Name;
        foreach (var t in CurrentTools())
        {
            var description = (t.Entry.Description ?? $"Send '{t.Entry.Message}' to '{t.Entry.Target}' as '{t.Entry.Sender}' in org '{orgName}'.")
                + $" Runs the verified route `{t.Entry.Sender}: {t.Entry.Message} -> {t.Entry.Target}` through the org's ingress, policies and role tasks."
                + $" Returns the outcome, or a receipt_id to follow with {StatusToolName}.";
            var tool = new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = description,
                ["inputSchema"] = t.InputSchema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = false,
                    ["destructiveHint"] = t.Entry.Destructive,
                    ["idempotentHint"] = false,
                    ["openWorldHint"] = false
                }
            };
            if (t.Entry.Title is { } title)
            {
                tool["title"] = title;
                tool["annotations"]!["title"] = title;
            }
            tools.Add(tool);
        }
        tools.Add(new JsonObject
        {
            ["name"] = StatusToolName,
            ["title"] = "Follow a workflow receipt",
            ["description"] = "Returns the current status, outputs and any pending role tasks of a workflow started by one of this server's tools. "
                + "Pass the receipt_id from that call; wait_sec long-polls until it finishes.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["receipt_id"] = new JsonObject { ["type"] = "string", ["description"] = "The receipt_id returned by a workflow tool." },
                    ["wait_sec"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["description"] = "Optional. Seconds to wait for the workflow to finish." }
                },
                ["required"] = new JsonArray("receipt_id"),
                ["additionalProperties"] = false
            },
            ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["idempotentHint"] = true, ["openWorldHint"] = false }
        });
        return new JsonObject { ["tools"] = tools };
    }

    private async Task<JsonObject?> CallAsync(ResolvedTool tool, JsonObject arguments, string principal, string? headerKey, CancellationToken clientAborted)
    {
        var payloadNode = (JsonObject)arguments.DeepClone();
        string? idempotencyKey = null;
        if (payloadNode.Remove(IdempotencyArgument, out var keyNode))
        {
            if (keyNode is not JsonValue kv || !kv.TryGetValue<string>(out idempotencyKey))
                return ToolError("invalid_arguments", $"{IdempotencyArgument} must be a string.");
        }
        idempotencyKey ??= headerKey;
        if (idempotencyKey is not null && (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > MaxIdempotencyKeyLength))
            return ToolError("invalid_arguments", $"{IdempotencyArgument} must be a nonblank string of 1-{MaxIdempotencyKeyLength} characters.");
        if (McpArgumentValidator.Validate(tool.InputSchema, payloadNode) is { } argError)
            return ToolError("invalid_arguments", argError);

        // The client never picks the envelope or correlation id: both are minted here (derived from the key so a retry
        // with the same key and arguments is a duplicate of the first call, not a conflict). The sender is configuration.
        var scope = _inbox.Scope;
        string envelopeId, correlationId;
        if (idempotencyKey is not null)
        {
            var digest = Hash("autoorg.mcp_env.v1", scope, tool.Name, principal, idempotencyKey);
            envelopeId = EnvelopePrefix + digest[..32];
            correlationId = "mcp_corr_" + digest[32..64];
        }
        else
        {
            envelopeId = EnvelopePrefix + Guid.NewGuid().ToString("N");
            correlationId = "mcp_corr_" + Guid.NewGuid().ToString("N");
        }
        // A retry can reorder JSON object members without changing the request.
        string rawBody;
        try
        {
            rawBody = CanonicalJson.Serialize(JsonSerializer.SerializeToElement(new
            {
                tool = tool.Name, sender = tool.Entry.Sender, target = tool.Entry.Target,
                msgType = tool.Entry.Message, payload = payloadNode
            }));
        }
        catch (FormatException)
        {
            return ToolError("invalid_arguments", "Arguments must be valid JSON with finite numeric values.");
        }
        var env = new OrgEnvelope(envelopeId, correlationId, tool.Entry.Sender, tool.Entry.Target, tool.Entry.Message,
            ServerJsonHelpers.ConvertPayload(payloadNode));

        var wait = TimeSpan.FromSeconds(_binding.WaitSeconds);
        var attribution = Attribution(tool.Name, principal);
        var result = await InboxHttp.SubmitCoreAsync(_inbox, env, rawBody, explicitEnvelopeId: idempotencyKey is not null,
            authenticated: attribution, ingressPod: _ingressPod, wait: wait, clientAborted: clientAborted).ConfigureAwait(false);
        if (result.ClientGone) return null;
        // An entry admitted by plain HTTP ingress under the same envelope id is never adopted as this call.
        if (result.Entry is { } existing && existing.Admission.Authenticated != attribution)
            return ToolError("idempotency_conflict", "This idempotency key was already used for a different request.");
        _logger?.LogInformation("MCP tool {Tool} -> {Target}/{MsgType} envelope={EnvelopeId} status={Status}",
            tool.Name, tool.Entry.Target, tool.Entry.Message, envelopeId, result.StatusCode);

        var body = result.Body ?? new Dictionary<string, object?>();
        if (!result.Admitted)
        {
            var rejected = new JsonObject
            {
                ["status"] = "rejected",
                ["code"] = body.GetValueOrDefault("code") as string ?? (result.StatusCode == 422 ? "route_denied" : "rejected"),
                ["error"] = body.GetValueOrDefault("error") as string
            };
            if (result.Headers.TryGetValue("Retry-After", out var retry)) rejected["retry_after_sec"] = int.Parse(retry, CultureInfo.InvariantCulture);
            return ToolResult(rejected, isError: true);
        }

        var entry = result.Entry!;
        var receiptId = result.Admission!.ReceiptId;
        if (result.StatusCode is StatusCodes.Status202Accepted or 200)
            return ToolResult(await DescribeAsync(entry, receiptId, clientAborted).ConfigureAwait(false), isError: false);
        var failed = await DescribeAsync(entry, receiptId, clientAborted).ConfigureAwait(false);
        failed["code"] = body.GetValueOrDefault("code") as string;
        failed["error"] = body.GetValueOrDefault("error") as string;
        return ToolResult(failed, isError: true);
    }

    private async Task<JsonObject> StatusAsync(JsonObject arguments, string principal, CancellationToken ct)
    {
        var receiptId = arguments["receipt_id"] is JsonValue r && r.TryGetValue<string>(out var rs) ? rs : null;
        if (string.IsNullOrWhiteSpace(receiptId))
            return ToolError("invalid_arguments", "receipt_id is required.");
        double waitSec = 0;
        if (arguments["wait_sec"] is { } w && (w is not JsonValue wv || !wv.TryGetValue(out waitSec) || !double.IsFinite(waitSec) || waitSec < 0))
            return ToolError("invalid_arguments", "wait_sec must be a number >= 0.");
        if (arguments.Any(p => p.Key is not ("receipt_id" or "wait_sec")))
            return ToolError("invalid_arguments", "Only receipt_id and wait_sec are accepted.");

        var entry = await _inbox.FindByReceiptAsync(receiptId, ct).ConfigureAwait(false);
        // Only work this caller started through a tool still exposed on the same route is visible here, by the attribution
        // durably recorded at admission (never the client-choosable envelope id); anything else looks unknown.
        if (entry is null || !entry.Admission.Authenticated.StartsWith(AttributionPrefix, StringComparison.Ordinal)
            || !CurrentTools().Any(t => t.Entry.Sender == entry.Envelope.Sender && t.Entry.Target == entry.Envelope.Target
                && t.Entry.Message == entry.Envelope.MsgType && entry.Admission.Authenticated == Attribution(t.Name, principal)))
            return ToolError("unknown_receipt", "Unknown or expired receipt.");

        if (waitSec > 0 && !InboxStatus.IsTerminal(entry.Status))
        {
            var capped = TimeSpan.FromSeconds(Math.Min(waitSec, _inbox.Options.MaxPreferWait.TotalSeconds));
            entry = await _inbox.WaitForTerminalAsync(entry.EnvelopeId, capped, ct).ConfigureAwait(false) ?? entry;
        }
        var described = await DescribeAsync(entry, receiptId, ct).ConfigureAwait(false);
        var failed = InboxStatus.IsTerminal(entry.Status) && entry.Status != InboxStatus.Completed;
        if (failed)
        {
            described["code"] = entry.Outcome ?? entry.Status;
            described["error"] = IngressInbox.PublicError(entry) ?? $"The message ended {entry.Status}.";
        }
        return ToolResult(described, isError: failed);
    }

    /// <summary>
    /// The honest state of one workflow: <c>pending</c> (queued or running), <c>awaiting_role_task</c> (finished its turn and
    /// parked on a role task), <c>completed</c>, <c>incomplete</c> (finished, but some of its outputs cannot be confirmed),
    /// <c>failed</c>, or <c>unknown</c> (its outputs or role tasks could not be read right now). Outputs and role tasks are only
    /// this entry's own (attributed to its envelope id), never other work sharing the correlation.
    /// </summary>
    private async Task<JsonObject> DescribeAsync(InboxEntry entry, string receiptId, CancellationToken ct)
    {
        var correlationId = entry.Envelope.CorrelationId;
        var finished = entry.Status is InboxStatus.HandedOff or InboxStatus.Completed;
        JsonArray outputs = [];
        var outputsComplete = true;
        string? unavailable = null;
        // A deferred response can emit outputs and then remove its pending task. Read tasks
        // first so we don't combine pre-response outputs with a post-response empty inbox.
        IReadOnlyList<McpPendingRoleTask> roleTasks = [];
        if (finished && _roleTasks is not null)
        {
            try { roleTasks = await _roleTasks(correlationId, entry.EnvelopeId, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Could not list pending role tasks for {EnvelopeId}", entry.EnvelopeId);
                unavailable = "role tasks";
            }
        }
        if (finished)
        {
            try
            {
                var own = await _inbox.EntryOutputsAsync(entry, ct).ConfigureAwait(false);
                outputs = JsonSerializer.SerializeToNode(own.Outputs.Select(o => new { o.Sender, o.MsgType, o.Payload }).ToList(), Json) as JsonArray ?? [];
                outputsComplete = own.Complete;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Could not read outputs of {EnvelopeId}", entry.EnvelopeId);
                unavailable = "outputs";
            }
        }

        string status = entry.Status switch
        {
            _ when !finished && InboxStatus.IsTerminal(entry.Status) => "failed",
            _ when !finished => "pending",
            _ when unavailable is not null => "unknown",
            _ when roleTasks.Count > 0 => "awaiting_role_task",
            InboxStatus.Completed when outputsComplete => "completed",
            InboxStatus.Completed => "incomplete",
            _ => "pending"
        };
        var result = new JsonObject
        {
            ["status"] = status,
            ["receipt_id"] = receiptId,
            ["correlation_id"] = correlationId,
            ["inbox_status"] = entry.Status,
            ["outcome"] = entry.Outcome,
            ["outputs"] = outputs,
            ["outputs_complete"] = status == "completed"
        };
        if (unavailable is not null)
        {
            result["code"] = "status_unavailable";
            result["error"] = $"The workflow's {unavailable} could not be read right now; call {StatusToolName} again.";
        }
        else if (status == "incomplete")
            result["error"] = "The workflow finished, but not all of its outputs could be confirmed; the outputs listed may be partial.";
        if (roleTasks.Count > 0)
            result["pending_role_tasks"] = new JsonArray(roleTasks.Select(t => (JsonNode)new JsonObject
            {
                ["role"] = t.Role,
                ["task"] = t.Task,
                ["requested_at"] = t.RequestedAt?.ToString("O", CultureInfo.InvariantCulture),
                ["expires_at"] = t.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture)
            }).ToArray());
        if (status is "pending" or "awaiting_role_task" or "unknown")
            result["next"] = $"Call {StatusToolName} with receipt_id '{receiptId}' to follow this workflow"
                + (status == "awaiting_role_task" ? "; it continues once the listed role responds through the org's role-task inbox." : ".");
        return result;
    }

    private static JsonObject ToolResult(JsonObject structured, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString() }),
        ["structuredContent"] = structured,
        ["isError"] = isError
    };

    private static JsonObject ToolError(string code, string error) =>
        ToolResult(new JsonObject { ["status"] = "rejected", ["code"] = code, ["error"] = error }, isError: true);

    private static IResult RpcResult(JsonNode id, JsonObject result) => Results.Text(
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString(), "application/json", Encoding.UTF8);

    private static IResult RpcError(JsonNode? id, int code, string message, int httpStatus = 200) => Results.Text(
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString(),
        "application/json", Encoding.UTF8, httpStatus);

    /// <summary>
    /// The durable provenance of an MCP admission: which tool and which caller (bearer token holder, JWT subject, or the
    /// loopback client) admitted it. Plain HTTP ingress records <c>none</c>/<c>hmac</c>/... here, so it never matches.
    /// </summary>
    private string Attribution(string toolName, string principal)
    {
        var kind = principal == "local" ? "local" : principal.StartsWith("jwt:", StringComparison.Ordinal) ? "jwt" : "token";
        return $"{AttributionPrefix}{kind}:{Hash("autoorg.mcp_attr.v1", _inbox.Scope, toolName, principal)[..32]}";
    }

    private static string Hash(params string[] fields) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(IngressLane.EncodeLengthPrefixed(fields)))).ToLowerInvariant();
}

/// <summary>
/// Checks tool arguments against the message schema built by <see cref="ServerOpenApi.BuildMessageSchema"/> so an agent gets a
/// precise, correctable error. The engine still coerces and enforces declared types and contracts after admission.
/// </summary>
internal static class McpArgumentValidator
{
    public static string? Validate(JsonObject schema, JsonObject value) => ValidateNode(schema, value, "arguments");

    private static string? ValidateNode(JsonObject schema, JsonNode? value, string path)
    {
        var types = schema["type"] switch
        {
            JsonArray a => a.Select(t => t!.GetValue<string>()).ToArray(),
            JsonValue v => [v.GetValue<string>()],
            _ => []
        };
        if (value is null)
            return types.Contains("null") ? null : $"{path} must not be null.";
        var kind = value.GetValueKind();
        bool Matches(string t) => t switch
        {
            "object" => kind == JsonValueKind.Object,
            "array" => kind == JsonValueKind.Array,
            "string" => kind == JsonValueKind.String,
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "number" => kind == JsonValueKind.Number && value.AsValue().TryGetValue<double>(out var n) && double.IsFinite(n),
            "integer" => kind == JsonValueKind.Number && value.AsValue().TryGetValue<decimal>(out var d) && decimal.Truncate(d) == d,
            _ => false
        };
        if (types.Length > 0 && !types.Any(Matches))
            return $"{path} must be {string.Join(" or ", types)}.";

        if (schema["enum"] is JsonArray allowed && kind == JsonValueKind.String
            && !allowed.Any(a => a is JsonValue av && av.TryGetValue<string>(out var s) && s == value.GetValue<string>()))
            return $"{path} must be one of: {string.Join(", ", allowed.Where(a => a is not null).Select(a => a!.ToJsonString()))}.";

        if (kind == JsonValueKind.Object && schema["properties"] is JsonObject props)
        {
            var obj = value.AsObject();
            if (schema["additionalProperties"] is JsonValue ap && ap.GetValueKind() == JsonValueKind.False)
                foreach (var (k, _) in obj)
                    if (!props.ContainsKey(k))
                        return $"{path}.{k} is not a field of this message. Expected: {string.Join(", ", props.Select(p => p.Key))}.";
            if (schema["required"] is JsonArray required)
                foreach (var r in required)
                    if (r is JsonValue rv && rv.TryGetValue<string>(out var name) && !obj.ContainsKey(name))
                        return $"{path}.{name} is required.";
            foreach (var (k, v) in obj)
                if (props[k] is JsonObject propSchema && ValidateNode(propSchema, v, $"{path}.{k}") is { } err)
                    return err;
        }
        if (kind == JsonValueKind.Array && schema["items"] is JsonObject items)
        {
            var i = 0;
            foreach (var item in value.AsArray())
                if (ValidateNode(items, item, $"{path}[{i++}]") is { } err)
                    return err;
        }
        return null;
    }
}
