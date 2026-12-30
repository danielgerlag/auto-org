using AutoOrg.Runtime.Maf;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <param name="Always">Look for stale batches even when this process counts none, because another deliverer may have left one.</param>
/// <param name="Owner">Limits concurrency per person on a hosted server; null shares the server's limit.</param>
internal sealed record OutboxRecoveryTarget(string OrgId, OrgFabricEngine Engine, bool Always, string? Owner = null);

/// <summary>
/// The stale-batch reaper: finishes committed outbox batches whose deliverer crashed, and refreshes the backlog numbers in
/// `/healthz`. Each org recovers on its own, so a delivery that hangs or fails in one doesn't hold up the others.
/// </summary>
internal sealed class OutboxRecoveryService(
    Func<IEnumerable<OutboxRecoveryTarget>> targets, IHostApplicationLifetime lifetime, ILogger logger)
    : PeriodicService(TimeSpan.FromSeconds(2), lifetime, logger)
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);

    // Only the service's own loop touches these.
    private readonly Dictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _byOwner = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _shared = new(8, 8);

    protected override Task RunOnceAsync(CancellationToken stopping)
    {
        foreach (var orgId in _running.Where(r => r.Value.IsCompleted).Select(r => r.Key).ToList()) _running.Remove(orgId);
        foreach (var target in targets())
            if (!_running.ContainsKey(target.OrgId))
                _running[target.OrgId] = RecoverAsync(target, PlacesFor(target.Owner), stopping);
        return Task.CompletedTask;
    }

    protected override Task DrainAsync() => Task.WhenAll(_running.Values);

    private SemaphoreSlim PlacesFor(string? owner)
    {
        if (owner is null) return _shared;
        if (!_byOwner.TryGetValue(owner, out var places)) _byOwner[owner] = places = new SemaphoreSlim(2, 2);
        return places;
    }

    private async Task RecoverAsync(OutboxRecoveryTarget target, SemaphoreSlim places, CancellationToken stopping)
    {
        try
        {
            await places.WaitAsync(stopping).ConfigureAwait(false);
            try
            {
                var stats = await target.Engine.RefreshOutboxStatsAsync(stopping).ConfigureAwait(false);
                if (target.Always || stats.PendingBatches > 0)
                    await target.Engine.RecoverStaleDistributedOutboxesAsync(StaleAfter, stopping).ConfigureAwait(false);
            }
            finally { places.Release(); }
        }
        catch (Exception) when (stopping.IsCancellationRequested) { }
        catch (Exception ex) { Logger.LogWarning(ex, "Outbox recovery of {OrgId} failed; will retry", target.OrgId); }
    }
}
