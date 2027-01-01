namespace AutoOrg.Runtime;

/// <summary>
/// A stateful turn holds its registration across reentrant waits, even when it releases the state lock.
/// An upgrade migrates only when admission is closed and no turns remain.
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

    /// <summary>Orleans callbacks can depend on another message to this grain. Let it enter
    /// during the drain, then recheck for idle while holding the admission gate.</summary>
    public async Task<IDisposable> PauseTurnsAsync(CancellationToken ct, bool admitWhileDraining = false)
    {
        while (true)
        {
            await _upgradeGate.WaitAsync(ct).ConfigureAwait(false);
            Task drained;
            lock (_activeTurnsLock)
            {
                if (_activeTurns == 0) return new Releaser(() => _upgradeGate.Release());
                _turnsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = _turnsDrained.Task;
            }
            if (admitWhileDraining)
            {
                _upgradeGate.Release();
                await drained.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                await drained.WaitAsync(ct).ConfigureAwait(false);
                return new Releaser(() => _upgradeGate.Release());
            }
            catch
            {
                _upgradeGate.Release();
                throw;
            }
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
