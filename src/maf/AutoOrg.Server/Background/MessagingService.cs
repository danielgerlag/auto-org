using AutoOrg.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

internal sealed class MessagingService(MessagingHost host, IngressInbox inbox, IHostApplicationLifetime lifetime, ILogger logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        try
        {
            await host.RunAsync(inbox, stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogCritical("Messaging consumer failed ({ErrorType}); stopping appliance.", ex.GetType().Name);
            lifetime.StopApplication();
        }
    }
}
