using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>Owned by the host from provider initialization until the last consumer has shut down.</summary>
internal sealed class PluginLifetime : IAsyncDisposable
{
    private readonly Stack<IPluginLifecycle> _started = new();

    public async Task StartAsync(RuntimeProviders providers, CancellationToken cancellationToken)
    {
        foreach (var lifecycle in providers.Lifecycles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Stop even a partially initialized resource when startup fails.
            _started.Push(lifecycle);
            await lifecycle.StartAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => StopAsync();

    internal async ValueTask StopAsync()
    {
        List<Exception>? failures = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (_started.TryPop(out var lifecycle))
        {
            try { await lifecycle.StopAsync(limit.Token).ConfigureAwait(false); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (failures is not null) throw new AggregateException("Plugin shutdown failed.", failures);
    }
}
