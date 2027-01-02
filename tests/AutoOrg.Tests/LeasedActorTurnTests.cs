using AutoOrg.Core;
using AutoOrg.Runtime;
using Xunit;

namespace AutoOrg.Tests;

public sealed class LeasedActorTurnTests
{
    [Fact]
    public async Task RenewalFailureInvalidatesTheTurnWithoutReacquiring()
    {
        var turn = new FailingTurn();
        await using (await turn.OpenAsync())
        {
            await turn.Renewed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                turn.CommitAsync(PersistenceContractTests.State(2)));
            Assert.IsType<IOException>(error.InnerException);
            Assert.Equal(1, turn.Acquisitions);
        }
        Assert.Equal("original", turn.Released);
    }

    private sealed class FastClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(10), period);
    }

    private sealed class FailingTurn() : LeasedActorTurn(new FastClock())
    {
        public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Acquisitions { get; private set; }
        public string? Released { get; private set; }
        public Task<IAsyncDisposable> OpenAsync() => AcquireAsync(default);

        protected override Task<string?> TryAcquireAsync(long nowMs, long expiresMs, CancellationToken ct)
        {
            Acquisitions++;
            return Task.FromResult<string?>("original");
        }

        protected override Task<string?> RenewAsync(string etag, long expiresMs, CancellationToken ct)
        {
            Renewed.SetResult();
            throw new IOException("Lost renewal response");
        }

        protected override Task<string?> WriteAsync(string etag, long expiresMs, ActorInstanceState state,
            ActorDeliveryBatch? batch, CancellationToken ct) => throw new Xunit.Sdk.XunitException("Stale write");

        protected override Task ReleaseAsync(string etag, CancellationToken ct)
        {
            Released = etag;
            return Task.CompletedTask;
        }
    }
}
