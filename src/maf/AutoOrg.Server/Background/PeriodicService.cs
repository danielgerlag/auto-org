using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>
/// Repeats a pass with a pause in between until the application begins to stop. Only that ends it: a pass that fails, or is
/// cancelled by something else such as an HTTP timeout, is logged and retried.
/// </summary>
internal abstract class PeriodicService(
    TimeSpan interval, IHostApplicationLifetime lifetime, ILogger logger, bool runAtStart = false) : BackgroundService
{
    protected ILogger Logger => logger;

    protected abstract Task RunOnceAsync(CancellationToken stopping);

    /// <summary>Waits for work that a pass started but did not wait for.</summary>
    protected virtual Task DrainAsync() => Task.CompletedTask;

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The host stops its services only after open requests have drained; passes end as soon as stopping begins.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var stopping = stop.Token;
        try
        {
            if (!runAtStart) await Task.Delay(interval, stopping).ConfigureAwait(false);
            while (true)
            {
                try { await RunOnceAsync(stopping).ConfigureAwait(false); }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    logger.LogError(ex, "{Service} failed; will retry", GetType().Name);
                }
                await Task.Delay(interval, stopping).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested) { }
        await DrainAsync().ConfigureAwait(false);
    }
}
