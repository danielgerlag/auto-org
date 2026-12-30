using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>
/// The reliable path of API mode (`PollRegistry` in MultiOrgControlPlane.tla): brings every mounted org in line with the
/// registry, for when a change notification was missed or an earlier mount failed.
/// </summary>
/// <param name="reconcile">Syncs one org under its mount gate and handles its own failures.</param>
/// <param name="purgePending">Retries the inbox purges of deleted orgs that have not succeeded yet.</param>
internal sealed class RegistryReconciliationService(
    IOrgRegistryStore registry,
    Func<IEnumerable<string>> mountedOrgIds,
    Func<string, CancellationToken, Task> reconcile,
    Func<Task> purgePending,
    IHostApplicationLifetime lifetime,
    ILogger logger)
    : PeriodicService(TimeSpan.FromSeconds(5), lifetime, logger)
{
    protected override async Task RunOnceAsync(CancellationToken stopping)
    {
        await purgePending().ConfigureAwait(false);
        var registered = (await registry.ListAsync(stopping).ConfigureAwait(false)).Select(r => r.OrgId).ToHashSet(StringComparer.Ordinal);
        foreach (var orgId in registered)
            await reconcile(orgId, stopping).ConfigureAwait(false);
        // The list is a snapshot: an org missing from it may have been deployed since. Reconciling re-reads each one under
        // its mount gate; only a confirmed deletion purges its scope.
        foreach (var orgId in mountedOrgIds().Where(id => !registered.Contains(id)).ToList())
            await reconcile(orgId, stopping).ConfigureAwait(false);
    }
}
