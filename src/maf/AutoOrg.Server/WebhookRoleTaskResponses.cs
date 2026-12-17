using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>Submits webhook-mode respond/callback bodies to the webhook role task broker.</summary>
internal static class WebhookRoleTaskResponses
{
    public static IResult SubmitWebhookResponse(
        WebhookRoleTaskBroker broker,
        OrgSpec spec,
        string? id,
        JsonObject body,
        string principal,
        string? reason,
        string signatureHex)
    {
        var lookup = id ?? body["taskId"]?.GetValue<string>() ?? body["correlationId"]?.GetValue<string>() ?? "";
        var matches = broker.FindPending(lookup);
        if (matches.Count == 0)
            return Results.NotFound(new { resolved = false, error = $"No pending webhook role task for '{lookup}'." });

        var only = matches.Count == 1 ? matches[0] : null;
        var taskId = only is not null && only.GateId == lookup ? lookup : body["taskId"]?.GetValue<string>() ?? only?.GateId ?? "";
        var taskName = body["taskName"]?.GetValue<string>() ?? only?.TaskName ?? "";
        var rawResp = RoleTaskResponseBinding.ReadResponseObject(body);
        var respSha = body["responseSha256"]?.GetValue<string>() ?? "";
        if (spec.RoleTaskDecls.FirstOrDefault(t => t.Name == taskName) is { } td)
        {
            if (!RoleTaskCodec.TryValidateResponse(spec, td, rawResp, out var coerced, out var verr))
                return Results.Json(new { resolved = false, error = verr }, statusCode: 400);
            rawResp = coerced;
            var expectedSha = RoleTaskCodec.ComputeResponseSha256(td, coerced);
            if (!string.IsNullOrEmpty(respSha) && !string.Equals(respSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { resolved = false, error = "Response payload does not match signed responseSha256." }, statusCode: 403);
            respSha = expectedSha;
        }

        var submission = new SignedRoleTaskResponse(
            CorrelationId: body["correlationId"]?.GetValue<string>() ?? only?.CorrelationId ?? "",
            ActorName: body["actorName"]?.GetValue<string>() ?? only?.ActorName ?? "",
            ActorKey: body["actorKey"]?.GetValue<string>() ?? only?.ActorKey ?? "",
            RoleName: body["roleName"]?.GetValue<string>() ?? only?.RoleName ?? "",
            TaskName: taskName,
            BoundHash: body["boundHash"]?.GetValue<string>() ?? only?.BoundHash ?? "",
            TaskId: taskId,
            PrincipalId: principal,
            Response: rawResp,
            ResponseSha256: respSha,
            ExpiresAtUnix: RoleTaskResponseBinding.ExpiresAt(body),
            SignatureHex: signatureHex,
            Reason: reason);

        if (!broker.TrySubmitSignedResponse(submission, out var err, out var conflict))
            return Results.Json(new { resolved = false, error = err }, statusCode: conflict ? 409 : 403);
        return Results.Json(new { resolved = true, taskId = submission.TaskId });
    }
}
