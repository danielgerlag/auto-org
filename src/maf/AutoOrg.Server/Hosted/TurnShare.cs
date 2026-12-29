using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>
/// How much one person can have going on in one replica. A turn keeps a database connection until the model or service it
/// calls has answered, and there are only so many: without a share for each, one person's slow calls stop everyone's work.
/// </summary>
internal sealed class TurnShare(int places)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _free = new(places, places);

    /// <summary>Waits without holding a connection. Work that doesn't get a place in time is tried again later.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
        => await _free.WaitAsync(Patience, ct).ConfigureAwait(false) ? new Place(_free)
            : throw new PostgresPoolSaturatedException($"This person already has {places} pieces of work running here.", retryAfterSeconds: 5);

    private sealed class Place(SemaphoreSlim free) : IDisposable
    {
        private int _left;
        public void Dispose() { if (Interlocked.Exchange(ref _left, 1) == 0) free.Release(); }
    }
}

/// <summary>An actor store whose turns count against one person's share.</summary>
internal sealed class SharedTurns(IDisposable place, IAsyncDisposable handle) : IActorTurn
{
    public static async Task<IAsyncDisposable> OpenAsync(TurnShare share, Func<Task<IAsyncDisposable>> open, CancellationToken ct)
    {
        var place = await share.EnterAsync(ct).ConfigureAwait(false);
        try { return new SharedTurns(place, await open().ConfigureAwait(false)); }
        catch
        {
            place.Dispose();
            throw;
        }
    }

    public Task CommitAsync(ActorInstanceState state, ActorDeliveryBatch? batch, CancellationToken ct) => ((IActorTurn)handle).CommitAsync(state, batch, ct);

    public async ValueTask DisposeAsync()
    {
        try { await handle.DisposeAsync().ConfigureAwait(false); }
        finally { place.Dispose(); }
    }
}
