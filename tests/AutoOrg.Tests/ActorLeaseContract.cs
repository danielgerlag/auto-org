using System.Diagnostics;
using AutoOrg.Runtime;
using Xunit;

namespace AutoOrg.Tests;

internal static class ActorLeaseContract
{
    private const string Actor = "Counter";
    private const string Key = "id/😃";

    public static async Task VerifyAsync(IActorStateStore store, IActorStateStore peer,
        Func<Task<string>> readLeaseTag, Func<Task> expire, string backend, string resource)
    {
        Assert.True(store.IsDistributed);
        var batch = PersistenceContractTests.Batch("once");
        var state = PersistenceContractTests.State(1);
        state.ProcessedEnvelopeIds.Add("once");
        await using (var first = await store.OpenTurnAsync(Actor, Key))
        {
            await first.CommitAsync(state, batch);
            await using (await peer.OpenTurnAsync(Actor, "different")) { }
            await AssertBusyAsync(peer);
            // The heartbeat must rotate the ETag, and a subsequent state write
            // must use that generation without dropping the pending batch.
            var tag = await readLeaseTag();
            var wait = Stopwatch.StartNew();
            while (await readLeaseTag() == tag)
            {
                Assert.True(wait.Elapsed < TimeSpan.FromSeconds(25), "Actor lease was never renewed.");
                await Task.Delay(500);
            }
            await first.CommitAsync(state);
        }

        // Simulate a paused process whose lock has expired. Let a successor win
        // before attempting either a stale write or a delayed release.
        await using var stale = await store.OpenTurnAsync(Actor, Key);
        await expire();
        await using (var next = await peer.OpenTurnAsync(Actor, Key))
        {
            var reloaded = await peer.LoadOneAsync(Actor, Key, PersistenceContractTests.Actor);
            Assert.Contains("once", reloaded!.State.ProcessedEnvelopeIds);
            await next.CommitAsync(reloaded.State);
            var successorTag = await readLeaseTag();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                stale.CommitAsync(PersistenceContractTests.State(99), batch));
            await stale.DisposeAsync();
            Assert.Equal(successorTag, await readLeaseTag());
            await AssertBusyAsync(store);
        }
        var result = await store.LoadOneAsync(Actor, Key, PersistenceContractTests.Actor);
        Assert.Equal(1, result!.State.Fields["count"]);
        Assert.Equal(batch.BatchId, Assert.Single(result.PendingBatches).BatchId);

        if (Environment.GetEnvironmentVariable("AUTOORG_LEASE_PEER") is { Length: > 0 } python)
            await VerifyPeerAsync(store, python, backend, resource);
    }

    private static async Task AssertBusyAsync(IActorStateStore store)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var unexpected = await store.OpenTurnAsync(Actor, Key, cancel.Token);
        });
    }

    private static async Task VerifyPeerAsync(IActorStateStore store, string python, string backend, string resource)
    {
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "-u", "-c", Peer, backend, resource, Actor, Key }
        };
        await using var first = await store.OpenTurnAsync(Actor, Key);
        using var process = Process.Start(start)!;
        try
        {
            async Task Expect(string expected) =>
                Assert.Equal(expected, await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            await Expect("busy");
            await first.DisposeAsync();
            await process.StandardInput.WriteLineAsync("go");
            await Expect("held");
            await AssertBusyAsync(store);
            // Abrupt exit leaves an orphan. Recover after the short Python lease expires.
            process.Kill();
            await process.WaitForExitAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var recovered = await store.OpenTurnAsync(Actor, Key, deadline.Token);
            var entry = await store.LoadOneAsync(Actor, Key, PersistenceContractTests.Actor);
            Assert.Equal(1, entry!.State.Fields["count"]);
            Assert.Equal(PersistenceContractTests.Batch("once").BatchId, Assert.Single(entry.PendingBatches).BatchId);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private const string Peer = """
        import os, sys
        backend, resource, actor, key = sys.argv[1:]
        if backend == "table":
            from autoorg_core.backends.azure_storage import AzureTableActorStateStore
            store = AzureTableActorStateStore(os.environ["AUTOORG_PERSISTENCE_AZURE"], resource)
        else:
            from autoorg_core.backends.cosmos import CosmosActorStateStore, CosmosOptions
            store = CosmosActorStateStore(CosmosOptions(resource, connection_string=os.environ["AUTOORG_PERSISTENCE_COSMOS"]))
        store.lock_wait_sec = 0.25
        try:
            with store.acquire_distributed_lock(actor, key):
                raise AssertionError("entered while .NET held the turn")
        except TimeoutError:
            print("busy")
        input()
        store.lock_wait_sec = 5
        store.lock_ttl_sec = 4
        with store.acquire_distributed_lock(actor, key):
            entry = store.load_one(actor, key)
            if "once" not in entry.state.processed_envelope_ids:
                raise AssertionError("duplicate input would be applied again")
            assert len(entry.pending_batches) == 1
            store.commit(actor, key, entry.state, None)
            print("held")
            input()
        """;
}
