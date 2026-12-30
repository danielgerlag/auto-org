using System.Threading.Channels;
using Microsoft.Extensions.Hosting;

namespace AutoOrg.Server;

/// <summary>Reloads the `--spec` file after it changes (`--watch`), once its edits have paused.</summary>
internal sealed class SpecWatchService(
    string specPath,
    Func<CancellationToken, Task<(bool Reloaded, string Detail)>> reload,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(250);

    // One slot is enough: a reload reads the whole file, so it covers every change that came before it.
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private FileSystemWatcher? _watcher;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(specPath);
        _watcher = new FileSystemWatcher(Path.GetDirectoryName(fullPath)!, Path.GetFileName(fullPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        _watcher.Changed += (_, _) => _changes.Writer.TryWrite(true);
        _watcher.Renamed += (_, _) => _changes.Writer.TryWrite(true);
        _watcher.EnableRaisingEvents = true;
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        try
        {
            while (await _changes.Reader.WaitToReadAsync(stop.Token).ConfigureAwait(false))
            {
                while (_changes.Reader.TryRead(out _)) await Task.Delay(QuietPeriod, stop.Token).ConfigureAwait(false);
                var (reloaded, detail) = await reload(stop.Token).ConfigureAwait(false);
                Console.WriteLine($"[aorg-server watch] {(reloaded ? "RELOADED" : "SKIPPED")}: {detail}");
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _watcher?.Dispose();
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _watcher?.Dispose();
        base.Dispose();
    }
}
