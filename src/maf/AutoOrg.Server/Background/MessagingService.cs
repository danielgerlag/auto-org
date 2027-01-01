using AutoOrg.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

internal sealed class MessagingService(MessagingHost host, IngressInbox inbox, IHostApplicationLifetime lifetime, ILogger logger)
    : BackgroundService
{
    public bool Failed { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        try
        {
            await host.RunAsync(inbox, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Failed = true;
            logger.LogCritical("Messaging consumer failed ({ErrorType}): {Reason}; stopping appliance.",
                ex.GetType().Name, ex.Message);
            lifetime.StopApplication();
        }
    }
}
