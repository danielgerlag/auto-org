using System.Text.Json.Nodes;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// Reads the gate-binding fields of a decide/callback body so signed decisions can address one gate
/// and carry the gate-bound (v2) signature inputs.
/// </summary>
internal static class ApprovalDecisionBinding
{
    public static long? ExpiresAt(JsonObject body)
        => body["expiresAt"] is JsonValue v && v.TryGetValue<long>(out var unix) ? unix : null;

    public static SignedApprovalDecision Bind(SignedApprovalDecision decision, JsonObject body, string? requestId, string? actorKey)
        => decision with
        {
            RequestId = body["requestId"]?.GetValue<string>() ?? requestId,
            ActorKey = body["actorKey"]?.GetValue<string>() ?? actorKey,
            ExpiresAtUnix = ExpiresAt(body)
        };

    /// <summary>
    /// Handles a decide/callback for <c>--approvals webhook</c>. <paramref name="id"/> is a gate request id, or
    /// (legacy) a correlation id, which only resolves when one pending gate in that correlation matches the decision.
    /// </summary>
    public static IResult SubmitWebhookDecision(
        WebhookHumanApprovalBroker broker,
        string? id,
        JsonObject body,
        string principal,
        bool approved,
        string reason,
        string signatureHex)
    {
        var lookup = id ?? body["requestId"]?.GetValue<string>() ?? body["correlationId"]?.GetValue<string>() ?? "";
        var matches = broker.FindPending(lookup);
        if (matches.Count == 0)
            return Results.NotFound(new { resolved = false, error = $"No pending webhook approval for '{lookup}'." });

        var only = matches.Count == 1 ? matches[0] : null;
        bool addressedByGate = only is not null && only.GateId == lookup;
        var decision = Bind(
            new SignedApprovalDecision(
                body["correlationId"]?.GetValue<string>() ?? matches[0].CorrelationId,
                body["actorName"]?.GetValue<string>() ?? only?.ActorName ?? "",
                body["roleName"]?.GetValue<string>() ?? only?.RoleName ?? "",
                body["boundHash"]?.GetValue<string>() ?? only?.BoundHash ?? "",
                principal, approved, reason, signatureHex),
            body,
            addressedByGate ? lookup : null,
            addressedByGate ? only!.ActorKey : null);
        if (!broker.TrySubmitSignedDecision(decision, out var err, out var conflict))
            return Results.Json(new { resolved = false, error = err }, statusCode: conflict ? 409 : 403);
        return Results.Json(new { resolved = true, requestId = decision.RequestId });
    }
}
