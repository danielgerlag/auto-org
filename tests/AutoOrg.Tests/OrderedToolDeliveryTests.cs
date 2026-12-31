using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

/// <summary>Exercises physical tool invocation order across independent committed batches.</summary>
public sealed class OrderedToolDeliveryTests
{
    private static OrgBundle Bundle(bool singleton = false, bool stateless = false)
    {
        var source = $$"""
            org OrderedWrites version "1.0"
            msg Changed(id: Id, n: Int)
            irreversible tool Log {
              write(n: Int) -> Str
            }
            {{(stateless ? "stateless actor Desk" : singleton ? "actor Desk" : "actor Desk[id: Id]")}} {
              {{(stateless ? "" : "state { last = 0 }")}}
              on c: Changed from Client {
                {{(stateless ? "" : "last = c.n")}}
                call Log.write(c.n)
              }
            }
            """;
        return OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
    }

    private sealed class Log(Func<int, string, CancellationToken, Task> write) : IOrgToolAdapter
    {
        public string ToolName => "Log";
        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx,
            IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            await write(Convert.ToInt32(args["n"]), ctx.IdempotencyKey!, ct);
            return "ok";
        }
    }

    private static OrgFabricEngine Engine(OrgBundle bundle, Log log, IActorStateStore? store = null)
        => new(bundle, ProofPolicy.DevBfs, new(new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>()), [log], new AutoRespondRoleTaskHandler(), actorStateStore: store) { OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 8) };

    private static OrgEnvelope Changed(int n, string key = "A")
        => new($"e{n}", $"c{n}", "Client", "Desk", "Changed", new Dictionary<string, object?> { ["id"] = key, ["n"] = n });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowToolAllowsLaterCommitsButSerializesWritesWithoutAReaper(bool singleton)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new ConcurrentQueue<int>();
        var bundle = Bundle(singleton);
        var log = new Log(async (n, _, token) =>
        {
            if (n == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            applied.Enqueue(n);
        });
        await using var engine = Engine(bundle, log);
        var first = await engine.SubmitExternalWithHandoffAsync(Changed(1), ct);
        var delivering = engine.DeliverPendingAsync(first, ct);
        await entered.Task.WaitAsync(ct);
        try
        {
            var second = await engine.SubmitExternalWithHandoffAsync(Changed(2, singleton ? "B" : "A"), ct);
            Assert.False(await engine.DeliverPendingAsync(second, ct));
            Assert.Empty(applied);
            Assert.Equal(2, engine.GetActorState("Desk", singleton ? "__singleton__" : "A")!["last"]);
            if (!singleton)
            {
                var independent = await engine.SubmitExternalWithHandoffAsync(Changed(3, "B"), ct);
                Assert.True(await engine.DeliverPendingAsync(independent, ct));
                Assert.Equal([3], applied.ToArray());
            }
        }
        finally { release.TrySetResult(); }
        Assert.True(await delivering);
        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(ct: ct);
        Assert.Equal(singleton ? new[] { 1, 2 } : [3, 1, 2], applied.ToArray());
    }

    [Fact]
    public async Task StatelessMessagesDoNotShareAnOrderingKey()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new ConcurrentQueue<int>();
        await using var engine = Engine(Bundle(stateless: true), new Log(async (n, _, token) =>
        {
            if (n == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            applied.Enqueue(n);
        }));
        var first = engine.SubmitExternalWithHandoffAsync(Changed(1), timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        try
        {
            await engine.SubmitExternalWithHandoffAsync(Changed(2), timeout.Token);
            Assert.Equal([2], applied.ToArray());
        }
        finally { release.TrySetResult(); }
        await first;
        Assert.Equal([2, 1], applied.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyPersistedToolBatchesSurviveInterruptedDispatch(bool stateless)
    {
        var directory = Directory.CreateTempSubdirectory("autoorg-tool-restart-");
        try
        {
            var bundle = Bundle(stateless: stateless);
            var failure = new IOException("interrupted before write");
            var interrupted = new Log((_, _, _) => throw failure);
            await using (var owner = Engine(bundle, interrupted, new JsonDirActorStateStore(directory.FullName)))
            {
                // Stateful handoff stops at commit. A transient batch reaches the adapter inline.
                if (stateless)
                    Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => owner.SubmitExternalWithHandoffAsync(Changed(1))));
                else
                    Assert.Single((await owner.SubmitExternalWithHandoffAsync(Changed(1))).Pending);
            }

            var applied = new List<int>();
            var log = new Log((n, _, _) => { applied.Add(n); return Task.CompletedTask; });
            await using var restarted = Engine(bundle, log, new JsonDirActorStateStore(directory.FullName));
            Assert.Equal(stateless ? 0 : 1, await restarted.RecoverPendingOutboxesAsync());
            Assert.Equal(0, await restarted.RecoverPendingOutboxesAsync());
            if (stateless) Assert.Empty(applied);
            else Assert.Equal(1, Assert.Single(applied));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RetryAndRestartKeepWritesInCommitOrder(bool singleton, bool lostResponse)
    {
        var applied = new ConcurrentQueue<int>();
        var seen = new ConcurrentDictionary<string, byte>();
        var attempts = new ConcurrentQueue<(int N, string Id)>();
        var log = new Log((n, id, _) =>
        {
            attempts.Enqueue((n, id));
            var fail = attempts.Count == 1;
            if ((!fail || lostResponse) && seen.TryAdd(id, 0)) applied.Enqueue(n);
            if (fail) throw new IOException("transient");
            return Task.CompletedTask;
        });
        var store = new InMemoryActorStateStore();
        var bundle = Bundle(singleton);
        await using (var first = Engine(bundle, log, store))
        {
            var head = await first.SubmitExternalWithHandoffAsync(Changed(1));
            await Assert.ThrowsAsync<IOException>(() => first.DeliverPendingAsync(head));
            var duplicate = await first.SubmitExternalWithHandoffAsync(Changed(1));
            Assert.Equal((InboxOutcome.DuplicateIgnored, true), (duplicate.Outcome, duplicate.Incomplete));
            var next = await first.SubmitExternalWithHandoffAsync(Changed(2));
            Assert.False(await first.DeliverPendingAsync(next));
            Assert.Single(attempts);
        }
        await using var restarted = Engine(bundle, log, store);
        Assert.Equal(2, await restarted.RecoverPendingOutboxesAsync());
        Assert.Equal([1, 2], applied.ToArray());
        var calls = attempts.ToArray();
        Assert.Equal([1, 1, 2], calls.Select(c => c.N));
        Assert.Equal(calls[0].Id, calls[1].Id);
        Assert.NotEqual(calls[0].Id, calls[2].Id);
        Assert.Equal(0, await restarted.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task CompletedInboxDoesNotReportDeferredWritesAsDelivered()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var applied = new ConcurrentQueue<int>();
        var calls = 0;
        await using var engine = Engine(Bundle(), new Log((n, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new IOException("retry");
            applied.Enqueue(n);
            return Task.CompletedTask;
        }));
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(),
            new IngressBindingEntry(LaneRelease: "completed", RetryBackoffMinSeconds: 0.01, RetryBackoffMaxSeconds: 0.02));
        await inbox.AdmitAsync(new IngressSubmission(Changed(1), "first", "test"));
        await inbox.AdmitAsync(new IngressSubmission(Changed(2), "second", "test"));
        inbox.Start();
        var first = await inbox.WaitForTerminalAsync("e1", TimeSpan.FromSeconds(10), timeout.Token);
        var second = await inbox.WaitForTerminalAsync("e2", TimeSpan.FromSeconds(10), timeout.Token);
        Assert.Equal((InboxStatus.Completed, InboxOutcome.DuplicateIgnored, false), (first!.Status, first.Outcome, first.OutputsComplete));
        Assert.Equal((InboxStatus.Completed, InboxOutcome.Committed, false), (second!.Status, second.Outcome, second.OutputsComplete));
        Assert.Empty(applied);
        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, timeout.Token);
        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(ct: timeout.Token);
        Assert.Equal([1, 2], applied.ToArray());
    }

    [Fact]
    public async Task LateReturnCannotAcknowledgeANewOwnersLeaseOrUnblockLaterTools()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var store = new InMemoryActorStateStore();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentDictionary<string, byte>();
        var applied = new ConcurrentQueue<int>();
        var log = new Log(async (n, id, ct) =>
        {
            if (seen.TryAdd(id, 0)) applied.Enqueue(n);
            if (n == 1 && started.TrySetResult()) await release.Task.WaitAsync(ct);
        });
        var bundle = Bundle();
        await using var owner = Engine(bundle, log, store);
        await using var replica = Engine(bundle, log, store);
        var head = await owner.SubmitExternalWithHandoffAsync(Changed(1));
        var id = Assert.Single(head.Pending).Batch.BatchId;
        var inFlight = owner.DeliverPendingAsync(head, timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        try
        {
            await owner.SubmitExternalWithHandoffAsync(Changed(2));
            // Expire the lease synchronously while the first holder is waiting for a response.
            Assert.True(await store.TryClaimBatchAsync("Desk", "A", id, owner.OutboxLeaseOwner, TimeSpan.Zero));
            Assert.True(await store.TryClaimBatchAsync("Desk", "A", id, replica.OutboxLeaseOwner, TimeSpan.FromMinutes(1)));
        }
        finally { release.TrySetResult(); }
        Assert.False(await inFlight);
        Assert.Equal(0, await owner.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero));
        Assert.Equal([1], applied.ToArray());
        Assert.Equal(2, (await store.LoadOneAsync("Desk", "A", bundle.Spec.Actors[0]))!.PendingBatches.Count);
        await replica.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, timeout.Token);
        await owner.InternalDelivery.WaitForDeferredDeliveriesAsync(ct: timeout.Token);
        Assert.Equal([1, 2], applied.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadHeadBlocksUntilOperatorRequeuesOrDiscards(bool requeue)
    {
        var applied = new ConcurrentQueue<int>();
        var bundle = Bundle();
        var store = new InMemoryActorStateStore();
        await using var engine = Engine(bundle, new Log((n, _, _) =>
        {
            applied.Enqueue(n);
            return Task.CompletedTask;
        }), store);
        var first = await engine.SubmitExternalWithHandoffAsync(Changed(1));
        var id = Assert.Single(first.Pending).Batch.BatchId;
        await store.RecordBatchFailureAsync("Desk", "A", id, new BatchFailure("park", DateTimeOffset.UtcNow, NextAttemptAtUtc: null));
        var next = await engine.SubmitExternalWithHandoffAsync(Changed(2));
        Assert.False(await engine.DeliverPendingAsync(next));
        Assert.Equal(0, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero));
        Assert.Empty(applied);
        if (requeue) Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await engine.RequeueDeadOutboxBatchAsync(id)).Change);
        else Assert.Equal(OrgFabricEngine.OutboxBatchChange.Done, (await engine.DiscardDeadOutboxBatchAsync(id)).Change);
        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        Assert.Equal(requeue ? new[] { 1, 2 } : [2], applied.ToArray());
    }
}
