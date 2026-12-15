using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>
/// Owner side of a rendezvous `/internal/deliver` hop, shared by the appliance and API mode (`/internal/orgs/{orgId}/deliver`).
/// A hop that awaits its cascade (a durable inbox with `lane_release = "completed"`, or a per-pod store) drains it before
/// answering. A receiver-commit hop answers at the owner's commit and delivers the committed batch right after the reply;
/// when it carries an inbox root, the owner completes the shared entry once that cascade drained. Anything else runs as today.
/// </summary>
internal static class ClusterDeliverHop
{
    public static async Task RunAsync(
        OrgFabricEngine engine, IngressInbox? inbox, OrgEnvelope env, Dictionary<string, object?> payload, JsonObject obj,
        HttpContext ctx, SemaphoreSlim ownerCascade, CancellationToken stopping, ILogger logger)
    {
        var receiverCommitOnly = obj["receiverCommitOnly"]?.GetValue<bool>() ?? false;
        var forwardedIngressRoot = obj["ingressRoot"]?.GetValue<bool>() ?? false;
        var awaitCascade = obj["awaitCascade"]?.GetValue<bool>() ?? false;
        var inboxRoot = obj["inboxRoot"]?.GetValue<bool>() ?? false;
        var stashReplay = obj["stashReplay"]?.GetValue<bool>() ?? false;
        var hopCount = Math.Max(0, obj["hopCount"]?.GetValue<int>() ?? obj["hop_count"]?.GetValue<int>() ?? 0);
        // Outputs of this hop's cascade belong to the inbox entry that started it on another pod.
        var rootEnvelopeId = obj["rootEnvelopeId"]?.GetValue<string>() is { Length: > 0 } explicitRoot
            ? explicitRoot
            : obj["inboxRootEnvelopeId"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(rootEnvelopeId))
        {
            engine.InboxRootEnvelopeId = rootEnvelopeId;
            if (env.RootEnvelopeId is null) env = env with { RootEnvelopeId = rootEnvelopeId };
        }

        if (awaitCascade && !forwardedIngressRoot)
        {
            // A durable inbox waits for this hop's whole cascade, including hops this pod forwards on.
            var handoff = await engine.SubmitExternalWithHandoffAsync(env, ctx.RequestAborted, awaitForwardedCascade: true, stashReplay: stashReplay, hopCount: hopCount).ConfigureAwait(false);
            ctx.Response.Headers["X-AutoOrg-Outcome"] = handoff.Outcome;
            await engine.DeliverPendingAsync(handoff, ctx.RequestAborted, awaitForwardedCascade: true).ConfigureAwait(false);
            return;
        }
        if (receiverCommitOnly && !forwardedIngressRoot)
        {
            // Run on the application-stopping token rather than RequestAborted: if the forwarder times out and retries,
            // letting the owner finish and commit avoids re-running pre-commit work (judges, tools, externs), and the
            // retry dedups via ProcessedEnvelopeIds.
            var handoff = await engine.SubmitExternalWithHandoffAsync(env, stopping, awaitForwardedCascade: false, stashReplay: stashReplay, hopCount: hopCount).ConfigureAwait(false);
            if (!ctx.RequestAborted.IsCancellationRequested && !ctx.Response.HasStarted)
                ctx.Response.Headers["X-AutoOrg-Outcome"] = handoff.Outcome;
            // A forwarded inbox root is completed here, once its cascade really drained (the shared store's
            // handed-off sweep covers a crash). A duplicate's cascade belongs to the delivery that committed it.
            var completeInboxEntry = inboxRoot && inbox is not null && handoff.Outcome != InboxOutcome.DuplicateIgnored;
            if (handoff.Pending.Count > 0 || completeInboxEntry)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ownerCascade.WaitAsync(stopping).ConfigureAwait(false);
                        try { await engine.DeliverPendingAsync(handoff, stopping, awaitForwardedCascade: inboxRoot).ConfigureAwait(false); }
                        finally { ownerCascade.Release(); }
                        if (completeInboxEntry)
                            await inbox!.CompleteForwardedRootAsync(env.EnvelopeId, stopping).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Deferred owner cascade for envelopeId={EnvelopeId} to the stale-batch reaper", env.EnvelopeId);
                    }
                });
            return;
        }
        await engine.SubmitExternalAsync(env.CorrelationId, env.Sender, env.Target, env.MsgType, payload, env.EnvelopeId,
            receiverCommitOnly ? stopping : ctx.RequestAborted,
            receiverCommitOnly: receiverCommitOnly, ingressRoot: forwardedIngressRoot, stashReplay: stashReplay, hopCount: hopCount).ConfigureAwait(false);
    }
}
