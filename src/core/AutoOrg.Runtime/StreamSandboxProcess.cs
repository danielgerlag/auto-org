using System.Text;
using System.Threading.Channels;

namespace AutoOrg.Runtime;

/// <summary>
/// Line-oriented stdio process attached over a remote stream. Output is pumped into a queue, writes are serialized,
/// and cancelling a write kills the process because a partial line would corrupt the protocol running over it.
/// </summary>
internal abstract class StreamSandboxProcess(string label) : ISandboxProcess
{
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private volatile bool _exited;
    private int _disposed;

    /// <summary>Passes each stdout line to <paramref name="onLine"/> until the stream ends.</summary>
    protected abstract Task PumpOutputAsync(Action<string> onLine, CancellationToken stopping);
    protected abstract Task SendAsync(byte[] bytes, CancellationToken ct);
    protected abstract void Abort();
    protected virtual ValueTask DisposeTransportAsync() => ValueTask.CompletedTask;

    public bool HasExited => _exited || Volatile.Read(ref _disposed) != 0;

    /// <summary>Starts reading output. Call once the derived class has opened its streams.</summary>
    protected void StartPump()
    {
        var stopping = _stopping.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await PumpOutputAsync(line => _lines.Writer.TryWrite(line), stopping).ConfigureAwait(false);
            }
            catch
            {
                // Stream closed or cancelled.
            }
            finally
            {
                _exited = true;
                _lines.Writer.TryComplete();
            }
        });
    }

    public async Task WriteLineAsync(string line, CancellationToken ct = default)
    {
        if (HasExited) throw new IOException($"{label} sandbox process has already exited.");
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var cancelReg = ct.Register(() => { _ = KillAsync(); });
            await SendAsync(bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct = default)
    {
        while (await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            if (_lines.Reader.TryRead(out var line)) return line;
        }
        return null;
    }

    public Task KillAsync(CancellationToken ct = default)
    {
        _exited = true;
        try { _stopping.Cancel(); } catch { }
        Abort();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await KillAsync().ConfigureAwait(false);
        await DisposeTransportAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }
}