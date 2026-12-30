using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoOrg.Server;

/// <summary>
/// The server's own background work, as one hosted service. A builder registers it before it builds the app and adds each
/// service once everything that service touches is wired, because most of it exists only after the app does.
/// </summary>
/// <remarks>
/// Services start with the host, before it accepts requests. Register after Orleans, so that they also start after the silo
/// and stop before it. All of them end when the application begins to stop, and the host waits for the pass in progress.
/// </remarks>
internal sealed class ServerBackgroundServices : IHostedService, IDisposable
{
    private readonly List<BackgroundService> _services = [];
    private bool _started;

    public static ServerBackgroundServices AddTo(IServiceCollection services)
    {
        var background = new ServerBackgroundServices();
        services.AddHostedService(_ => background);
        return background;
    }

    public void Add(BackgroundService service)
    {
        if (_started) throw new InvalidOperationException("Background services must be added before the server starts.");
        _services.Add(service);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _started = true;
        foreach (var service in _services) await service.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends every service and waits for its work until <paramref name="cancellationToken"/> gives up. Can be repeated.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
        => Task.WhenAll(_services.Select(service => service.StopAsync(cancellationToken)));

    public void Dispose()
    {
        foreach (var service in _services) service.Dispose();
    }
}
