namespace AutoOrg.Core;

/// <summary>
/// Rejects envelopes an external caller must never be able to submit: reserved timer/reminder
/// senders and message types, <c>ApprovalGranted</c>, and senders that name an internal
/// role, actor, or agent of the org. Every external entry point (HTTP ingress, the
/// visualizer dispatch endpoint, and the in-process ingress server) runs this check.
/// </summary>
public static class ExternalIngressGuard
{
    public const string ApprovalGrantedMsgType = "ApprovalGranted";

    public static bool IsReservedInternalEnvelope(string? sender, string? msgType)
        => string.Equals(sender, OrgStepKernel.TimerSender, StringComparison.Ordinal)
            || string.Equals(sender, OrgStepKernel.ReminderSender, StringComparison.Ordinal)
            || (msgType is not null && (msgType.StartsWith(OrgStepKernel.TimerSender + ":", StringComparison.Ordinal)
                || msgType.StartsWith(OrgStepKernel.ReminderSender + ":", StringComparison.Ordinal)));

    public static bool IsInternalPrincipal(OrgSpec spec, string? sender)
        => !string.IsNullOrEmpty(sender) && (
            string.Equals(sender, OrgStepKernel.TimerSender, StringComparison.Ordinal)
            || string.Equals(sender, OrgStepKernel.ReminderSender, StringComparison.Ordinal)
            || spec.Roles.Any(r => string.Equals(r.Name, sender, StringComparison.Ordinal))
            || spec.Actors.Any(a => string.Equals(a.Name, sender, StringComparison.Ordinal))
            || spec.Agents.Any(ag => string.Equals(ag.Name, sender, StringComparison.Ordinal)));

    public static bool Validate(OrgSpec spec, string? sender, string? msgType, out string error)
    {
        if (IsReservedInternalEnvelope(sender, msgType))
        {
            error = "Reserved internal timer/reminder envelopes cannot be submitted via external ingress.";
            return false;
        }
        if (string.Equals(msgType, ApprovalGrantedMsgType, StringComparison.Ordinal))
        {
            error = "ApprovalGranted cannot be submitted via external ingress; use the signed approvals endpoint.";
            return false;
        }
        if (IsInternalPrincipal(spec, sender))
        {
            error = $"Internal principal '{sender}' cannot be spoofed via external ingress.";
            return false;
        }
        error = "";
        return true;
    }
}
