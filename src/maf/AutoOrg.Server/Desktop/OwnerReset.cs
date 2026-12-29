namespace AutoOrg.Server;

/// <summary>
/// Removes a person's passkeys without that ever approving anything: their live organizations go back to draft, and what was
/// waiting for the old passkey is discarded, so a new one can't answer it. Safe to repeat when it was interrupted.
/// </summary>
internal static class OwnerReset
{
    /// <param name="settle">How long other processes may take to notice that an organization is a draft again.</param>
    public static async Task RunAsync(HostOwner owner, IOrgRegistryStore registry, IDeferredRoleTaskStore tasks, TimeSpan settle)
    {
        owner.Passkey.BeginReset();
        var orgs = await owner.OrgsAsync(default).ConfigureAwait(false);
        var stopped = false;
        foreach (var orgId in orgs.Select(o => o.OrgId))
        {
            await using var turn = await owner.Store.LockAsync($"org/{orgId}", default).ConfigureAwait(false);
            if (await registry.GetAsync(orgId).ConfigureAwait(false) is not { ToolMode: OrgDeploymentRecord.LiveMode } live) continue;
            // One on its way out isn't running, and cancelling its move asks the owner. One on its way in arrives as a draft.
            if (live.Status is OrgDeploymentRecord.Moving or OrgDeploymentRecord.Moved) continue;
            await registry.SaveAsync(live with { ToolMode = OrgDeploymentRecord.DraftMode }, live.IsMoving ? "move:owner_reset" : "owner_reset").ConfigureAwait(false);
            stopped = true;
        }
        if (stopped) await Task.Delay(settle).ConfigureAwait(false);
        foreach (var org in orgs)
            foreach (var mode in new[] { OrgDeploymentRecord.DraftMode, OrgDeploymentRecord.LiveMode })
            {
                var scope = DesktopProfile.StateScope(org, mode);
                foreach (var task in await tasks.ListAsync(scope, default).ConfigureAwait(false)) await tasks.TryRemoveAsync(scope, task.TaskId, default).ConfigureAwait(false);
            }
        foreach (var p in owner.Proposals.List()) owner.Proposals.Close(p.Id, ChangeProposal.Superseded, "The owner passkey was reset.");
        owner.Passkey.FinishReset();
    }
}
