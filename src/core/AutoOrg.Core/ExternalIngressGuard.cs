namespace AutoOrg.Core;

/// <summary>
/// Rejects envelopes an external caller must never be able to submit: reserved timer/reminder/timeout
/// senders and message types, declared <c>role_task</c> responses, and senders that name an internal
/// role, actor, or agent of the org. Every external entry point (HTTP ingress, the
/// visualizer dispatch endpoint, and the in-process ingress server) runs this check.
/// </summary>
public static class ExternalIngressGuard
{
    public static bool IsReservedInternalEnvelope(string? sender, string? msgType)
        => string.Equals(sender, OrgStepKernel.TimerSender, StringComparison.Ordinal)
            || string.Equals(sender, OrgStepKernel.ReminderSender, StringComparison.Ordinal)
            || string.Equals(sender, OrgStepKernel.RoleTaskTimeoutSender, StringComparison.Ordinal)
            || (msgType is not null && (msgType.StartsWith(OrgStepKernel.TimerSender + ":", StringComparison.Ordinal)
                || msgType.StartsWith(OrgStepKernel.ReminderSender + ":", StringComparison.Ordinal)
                || msgType.StartsWith(OrgStepKernel.RoleTaskTimeoutSender + ":", StringComparison.Ordinal)));

    public static bool IsInternalPrincipal(OrgSpec spec, string? sender)
        => !string.IsNullOrEmpty(sender) && (
            string.Equals(sender, OrgStepKernel.TimerSender, StringComparison.Ordinal)
            || string.Equals(sender, OrgStepKernel.ReminderSender, StringComparison.Ordinal)
            || string.Equals(sender, OrgStepKernel.RoleTaskTimeoutSender, StringComparison.Ordinal)
            || spec.Roles.Any(r => string.Equals(r.Name, sender, StringComparison.Ordinal))
            || spec.Actors.Any(a => string.Equals(a.Name, sender, StringComparison.Ordinal))
            || spec.Agents.Any(ag => string.Equals(ag.Name, sender, StringComparison.Ordinal)));

    public const string ExternalTarget = "External";

    /// <summary>
    /// Public ingress may only address a declared actor or agent. <c>External</c> is the org's output
    /// channel, so accepting it from outside would echo caller input to the egress hook. Hosts map a
    /// failure to <c>404</c>.
    /// </summary>
    public static bool ValidateTarget(OrgSpec spec, string? target, out string error)
    {
        if (string.Equals(target, ExternalTarget, StringComparison.Ordinal))
        {
            error = "Target 'External' is the org output channel and cannot be addressed via external ingress.";
            return false;
        }
        if (string.IsNullOrEmpty(target)
            || !(spec.Actors.Any(a => string.Equals(a.Name, target, StringComparison.Ordinal))
                || spec.Agents.Any(ag => string.Equals(ag.Name, target, StringComparison.Ordinal))))
        {
            error = $"Unknown actor or agent '{target}'.";
            return false;
        }
        error = "";
        return true;
    }

    /// <summary>
    /// Route preflight for a declared target, mirroring the engine's own checks: an actor needs a handler for
    /// <paramref name="msgType"/> that admits <paramref name="sender"/> (<see cref="OrgStepKernel.AuthorizeInboundRoute"/>),
    /// an agent must list <paramref name="msgType"/> in <c>receives</c>. Hosts map a failure to <c>422</c>.
    /// </summary>
    public static bool ValidateRoute(OrgSpec spec, string target, string sender, string msgType, out string error)
    {
        var actor = spec.Actors.FirstOrDefault(a => string.Equals(a.Name, target, StringComparison.Ordinal));
        if (actor is not null)
        {
            if (!actor.Handlers.Any(h => h.MsgType == msgType && (h.AllowedSources.Contains(sender) || h.AllowedSources.Contains("*"))))
            {
                error = $"OrgFabric Routing ACL Deny: '{sender}' is not permitted to send '{msgType}' to actor '{target}'.";
                return false;
            }
        }
        else if (spec.Agents.FirstOrDefault(a => string.Equals(a.Name, target, StringComparison.Ordinal)) is { } agent
            && !agent.Receives.Contains(msgType))
        {
            error = $"OrgFabric Routing ACL Deny: Agent '{target}' does not accept message '{msgType}'.";
            return false;
        }
        error = "";
        return true;
    }

    public static bool Validate(OrgSpec spec, string? sender, string? msgType, out string error)
    {
        if (IsReservedInternalEnvelope(sender, msgType))
        {
            error = "Reserved internal timer/reminder/timeout envelopes cannot be submitted via external ingress.";
            return false;
        }
        if (!string.IsNullOrEmpty(msgType) && spec.RoleTaskDecls.Any(t => string.Equals(t.Name, msgType, StringComparison.Ordinal)))
        {
            error = $"Role task '{msgType}' cannot be submitted via external ingress; use the signed role-tasks endpoint.";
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
