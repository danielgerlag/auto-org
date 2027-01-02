using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// A per-key actor turn for stores that can condition a state write and a lease
/// replacement on both ETags in one partition transaction. A turn never reacquires
/// a lost lease. The caller must open another turn and reload authoritative state.
/// </summary>
public abstract class LeasedActorTurn : IActorTurn
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeProvider _clock;
    private Task _heartbeat = Task.CompletedTask;
    private string? _etag;
    private DateTimeOffset _until;
    private Exception? _failure;
    private int _disposed;

    protected LeasedActorTurn(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;
    protected string Owner { get; } = Guid.NewGuid().ToString("N");

    // A null result means another owner won acquisition or invalidated our ETag.
    protected abstract Task<string?> TryAcquireAsync(long nowMs, long expiresMs, CancellationToken ct);
    protected abstract Task<string?> RenewAsync(string etag, long expiresMs, CancellationToken ct);
    protected abstract Task ReleaseAsync(string etag, CancellationToken ct);

    /// <summary>Replace the lease and merge state and outbox atomically. Retry actor conflicts only.</summary>
    protected abstract Task<string?> WriteAsync(string etag, long expiresMs, ActorInstanceState state,
        ActorDeliveryBatch? batch, CancellationToken ct);

    protected async Task<IAsyncDisposable> AcquireAsync(CancellationToken ct)
    {
        var deadline = _clock.GetUtcNow().AddMinutes(2);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = _clock.GetUtcNow();
            if (now >= deadline) throw new TimeoutException("Timed out waiting for the actor turn lease.");
            _until = now + Lifetime;
            _etag = await TryAcquireAsync(now.ToUnixTimeMilliseconds(), _until.ToUnixTimeMilliseconds(), ct).ConfigureAwait(false);
            if (_etag is not null)
            {
                if (_clock.GetUtcNow() >= _until) throw Lost();
                _heartbeat = HeartbeatAsync();
                return this;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(50, 151)), _clock, ct).ConfigureAwait(false);
        }
    }

    private InvalidOperationException Lost() => new("Actor turn lease lost. Reload state under a new turn.", _failure);

    private async Task HeartbeatAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(Lifetime / 3, _clock, _stop.Token).ConfigureAwait(false);
                await ReplaceAsync(null, null, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception) { /* ReplaceAsync latches the failure for the next commit. */ }
    }

    public Task CommitAsync(ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        => ReplaceAsync(state, batch, ct);

    private async Task ReplaceAsync(ActorInstanceState? state, ActorDeliveryBatch? batch, CancellationToken ct)
    {
        // Never let a heartbeat race the commit or release an older generation.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var now = _clock.GetUtcNow();
            if (_failure is not null || _etag is null || now >= _until) throw Lost();
            var until = now + Lifetime;
            var next = state is null
                ? await RenewAsync(_etag, until.ToUnixTimeMilliseconds(), ct).ConfigureAwait(false)
                : await WriteAsync(_etag, until.ToUnixTimeMilliseconds(), state, batch, ct).ConfigureAwait(false);
            _etag = next ?? throw Lost();
            _until = until;
        }
        catch (Exception ex)
        {
            _failure ??= ex;
            throw;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _heartbeat.ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (_etag is not null) await ReleaseAsync(_etag, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
            _gate.Release();
        }
    }
}
