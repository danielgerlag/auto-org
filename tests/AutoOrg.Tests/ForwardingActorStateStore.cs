using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Tests;

/// <summary>Forwards every member to an inner store, so a fake overrides only what it changes.</summary>
internal abstract class ForwardingActorStateStore(IActorStateStore inner) : IActorStateStore
{
    public virtual bool IsDistributed => inner.IsDistributed;
    public virtual string Capabilities => inner.Capabilities;
    public virtual Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
        => inner.LoadAllAsync(actors, ct);
    public virtual Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
        => inner.LoadOneAsync(actorName, key, actor, ct);
    public virtual Task<ActorDeliveryBatch?> LoadPendingBatchAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadPendingBatchAsync(actorName, key, actor, batchId, ct);
    public virtual Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadToolBatchHeadAsync(actorName, key, actor, batchId, ct);
    public virtual Task<ActorDeliveryBatch?> LoadExternalOutputBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadExternalOutputBatchHeadAsync(actorName, key, actor, batchId, ct);
    public virtual Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
        => inner.LoadStalePendingOutboxesAsync(actors, minAge, ct);
    public virtual Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => inner.AcquireDistributedLockAsync(actorName, key, ct);

    /// <summary>Commits through this store, so an overridden <see cref="CommitAsync"/> also sees the engine's turns.</summary>
    public virtual async Task<IActorTurn> OpenTurnAsync(string actorName, string key, CancellationToken ct = default)
        => new Turn(this, actorName, key, await AcquireDistributedLockAsync(actorName, key, ct));

    public virtual Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        => inner.CommitAsync(actorName, key, state, batch, ct);
    public virtual Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
        => inner.AcknowledgeAsync(actorName, key, batchId, ct);
    public virtual Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => inner.TryAcknowledgeBatchAsync(actorName, key, batchId, owner, ct);
    public virtual Task<ActorDeliveryBatch?> RecordBatchFailureAsync(string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
        => inner.RecordBatchFailureAsync(actorName, key, batchId, failure, ct);
    public virtual Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
        => inner.RecordClaimedBatchFailureAsync(actorName, key, batchId, owner, failure, ct);
    public virtual Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
        => inner.RequeueClaimedBatchAsync(actorName, key, batchId, owner, dead, restartWindow, deliveredThrough, ct);
    public virtual Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        => inner.TryClaimBatchAsync(actorName, key, batchId, owner, lease, ct);
    public virtual Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => inner.ReleaseBatchClaimAsync(actorName, key, batchId, owner, ct);
    public virtual Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
        => inner.TryCheckpointBatchAsync(actorName, key, batchId, owner, deliveredThrough, ct);
    public virtual Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
        => inner.GetPendingOutboxStatsAsync(actorPrefix, ct);

    private sealed class Turn(IActorStateStore store, string actorName, string key, IAsyncDisposable handle) : IActorTurn
    {
        public Task CommitAsync(ActorInstanceState state, ActorDeliveryBatch? batch, CancellationToken ct)
            => store.CommitAsync(actorName, key, state, batch, ct);
        public ValueTask DisposeAsync() => handle.DisposeAsync();
    }
}
