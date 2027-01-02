using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>Owned by the host from provider initialization until the last consumer has shut down.</summary>
internal sealed class PluginLifetime : IAsyncDisposable
{
    private RuntimeProviders? _active;
    private readonly Stack<(string Owner, IPluginLifecycle Resource)> _started = new();

    public async Task StartAsync(RuntimeProviders providers, CancellationToken cancellationToken)
    {
        foreach (var lifecycle in providers.Lifecycles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Stop even a partially initialized resource when startup fails.
            var id = PluginDiagnostics.Owner(providers, lifecycle);
            _started.Push((id, lifecycle));
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            try { await lifecycle.StartAsync(cancellationToken).ConfigureAwait(false); }
            catch
            {
                PluginDiagnostics.Failed(id, "startup");
                throw;
            }
            PluginDiagnostics.Started(providers, id, start);
        }
        _active = providers;
        PluginDiagnostics.Activate(providers);
    }

    public ValueTask DisposeAsync() => StopAsync();

    internal async ValueTask StopAsync()
    {
        if (_active is { } providers) PluginDiagnostics.Deactivate(providers);
        _active = null;
        List<Exception>? failures = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (_started.TryPop(out var lifecycle))
        {
            try { await lifecycle.Resource.StopAsync(limit.Token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                PluginDiagnostics.Failed(lifecycle.Owner, "shutdown");
                (failures ??= []).Add(ex);
            }
        }
        if (failures is not null) throw new AggregateException("Plugin shutdown failed.", failures);
    }
}
