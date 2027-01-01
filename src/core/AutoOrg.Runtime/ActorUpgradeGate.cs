namespace AutoOrg.Runtime;

/// <summary>
/// A stateful turn holds its registration across reentrant waits, even when it releases the state lock.
/// An upgrade closes admission and drains these registrations before migrating any fields.
/// </summary>
internal sealed class ActorUpgradeGate
{
    private readonly SemaphoreSlim _upgradeGate = new(1, 1);
    private readonly object _activeTurnsLock = new();
    private int _activeTurns;
    private TaskCompletionSource? _turnsDrained;

    /// <summary>Enters a turn: waits for a running upgrade and keeps the next one out until disposed.</summary>
    public async Task<IDisposable> EnterTurnAsync(CancellationToken ct)
    {
        await _upgradeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_activeTurnsLock) _activeTurns++;
        }
        finally { _upgradeGate.Release(); }
        return new Releaser(ExitTurn);
    }

    /// <summary>Holds off new turns and waits for the running ones, until disposed.</summary>
    public async Task<IDisposable> PauseTurnsAsync(CancellationToken ct)
    {
        await _upgradeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Task? drained = null;
            lock (_activeTurnsLock)
            {
                if (_activeTurns > 0)
                {
                    _turnsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    drained = _turnsDrained.Task;
                }
            }
            if (drained is not null) await drained.WaitAsync(ct).ConfigureAwait(false);
            return new Releaser(() => _upgradeGate.Release());
        }
        catch
        {
            _upgradeGate.Release();
            throw;
        }
    }

    private void ExitTurn()
    {
        TaskCompletionSource? drained = null;
        lock (_activeTurnsLock)
        {
            if (--_activeTurns == 0) (drained, _turnsDrained) = (_turnsDrained, null);
        }
        drained?.TrySetResult();
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) release();
        }
    }
}
