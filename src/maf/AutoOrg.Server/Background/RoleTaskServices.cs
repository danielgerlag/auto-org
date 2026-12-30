using AutoOrg.Runtime.Maf;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>Expires or escalates parked role tasks whose SLA ran out.</summary>
internal sealed class RoleTaskSlaService(
    Func<IEnumerable<(string OrgId, DeferredRoleTaskInbox Inbox)>> inboxes, IHostApplicationLifetime lifetime, ILogger logger)
    : PeriodicService(TimeSpan.FromSeconds(1), lifetime, logger)
{
    protected override async Task RunOnceAsync(CancellationToken stopping)
    {
        foreach (var (orgId, inbox) in inboxes())
        {
            try { await inbox.SweepExpiredAsync(ct: stopping).ConfigureAwait(false); }
            // This repeats every second, so an outage must not write a stack trace each time.
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                Logger.LogWarning("Role task SLA sweep failed for {OrgId}; will retry: {Error}", orgId, ex.Message);
            }
        }
    }
}

/// <summary>Finishes role task responses that were accepted but not delivered when a process stopped.</summary>
internal sealed class RoleTaskResponseRecoveryService(
    Func<IEnumerable<(string OrgId, DeferredRoleTaskInbox Inbox, OrgFabricEngine Engine)>> inboxes,
    IHostApplicationLifetime lifetime, ILogger logger)
    : PeriodicService(TimeSpan.FromMinutes(1), lifetime, logger, runAtStart: true)
{
    protected override async Task RunOnceAsync(CancellationToken stopping)
    {
        foreach (var (orgId, inbox, engine) in inboxes())
        {
            try { await inbox.RecoverStalledResponsesAsync(engine, ct: stopping).ConfigureAwait(false); }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                Logger.LogWarning(ex, "Role task response recovery failed for {OrgId}; will retry", orgId);
            }
        }
    }
}
