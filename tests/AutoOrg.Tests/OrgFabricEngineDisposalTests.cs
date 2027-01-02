using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class OrgFabricEngineDisposalTests
{
    private const string Source = """
        org Disposal
          msg Work(id: Id, n: Int)
          msg Done(id: Id, n: Int)
          extern wait(n: Int) -> Int
          actor Worker[id: Id] {
            state { last: Int = 0 }
            on m: Work from Client | Relay {
              let result = extern wait(m.n)
              last = result
              emit Done(m.id, result) -> External
            }
          }
          stateless actor Relay {
            on m: Work from Client { emit Work(m.id, m.n) -> Worker }
          }
          stateless actor Direct {
            on m: Work from Client {
              let result = extern wait(m.n)
              emit Done(m.id, result) -> External
            }
          }
        """;

    private sealed class Gate(int result, bool ignoresCancellation = false)
    {
        public int Result { get; } = result;
        public bool IgnoresCancellation { get; } = ignoresCancellation;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BlockingExtern : IOrgExternDispatcher
    {
        public ConcurrentDictionary<int, Gate> Gates { get; } = new();

        public async Task<object?> InvokeAsync(string externName, OrgCallContext ctx,
            IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Assert.Equal("wait", externName);
            var gate = Gates[Assert.IsType<int>(args["n"])];
            gate.Entered.TrySetResult();
            using var registration = ct.Register(() => gate.Cancelled.TrySetResult());
            try
            {
                if (gate.IgnoresCancellation) await gate.Release.Task.ConfigureAwait(false);
                else await gate.Release.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (ct.IsCancellationRequested) gate.Cancelled.TrySetResult();
            }
            return gate.Result;
        }
    }

    private static OrgFabricEngine Engine(BlockingExtern externs)
        => new(OrgBundle.Build(AorgParser.Parse(Source), Source), ProofPolicy.UnsafeUnverified,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [], new AutoRespondRoleTaskHandler(), externDispatcher: externs);

    private static Dictionary<string, object?> Payload(string key, int n) => new() { ["id"] = key, ["n"] = n };

    private static Task Submit(OrgFabricEngine engine, string key, int n, string envelope) =>
        engine.SubmitExternalAsync(key, "Client", "Worker", "Work", Payload(key, n), envelope);

    [Fact]
    public async Task Dispose_WaitsForAnActiveAndAQueuedTurnOnTheSameKey_AndDeliversTheirOutputs()
    {
        var externs = new BlockingExtern();
        var first = externs.Gates[1] = new Gate(1);
        var second = externs.Gates[2] = new Gate(2);
        await using var engine = Engine(externs);
        var turn1 = Submit(engine, "K", 1, "e1");
        await first.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var turn2 = Submit(engine, "K", 2, "e2");
        Assert.False(turn2.IsCompleted);

        var disposal = engine.DisposeAsync().AsTask();
        Assert.True(engine.IsDisposed);
        Assert.Same(disposal, engine.DisposeAsync().AsTask());
        Assert.False(disposal.IsCompleted);
        Assert.False(turn1.IsCompleted);
        Assert.False(turn2.IsCompleted);

        first.Release.TrySetResult();
        await turn1.WaitAsync(TimeSpan.FromSeconds(5));
        await second.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(disposal.IsCompleted);
        Assert.False(turn2.IsCompleted);
        second.Release.TrySetResult();

        await Task.WhenAll(turn2, disposal).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, engine.GetActorState("Worker", "K")!["last"]);
        Assert.Equal([1, 2], engine.GetExternalOutputs("K").Select(output => Assert.IsType<int>(output.Payload["n"])));
        Assert.False(first.Cancelled.Task.IsCompleted);
        Assert.False(second.Cancelled.Task.IsCompleted);
    }

    [Fact]
    public async Task Dispose_WaitsForIndependentTurns_AndRejectsNewEntryPointsWhileDraining()
    {
        var externs = new BlockingExtern();
        var first = externs.Gates[1] = new Gate(10);
        var second = externs.Gates[2] = new Gate(20);
        await using var engine = Engine(externs);
        var turn1 = Submit(engine, "A", 1, "e1");
        var turn2 = Submit(engine, "B", 2, "e2");
        await Task.WhenAll(first.Entered.Task, second.Entered.Task).WaitAsync(TimeSpan.FromSeconds(5));

        var disposal = engine.DisposeAsync().AsTask();
        Assert.True(engine.IsDisposed);
        Assert.False(disposal.IsCompleted);
        var rejected = Assert.Throws<ObjectDisposedException>(() => { _ = Submit(engine, "C", 3, "e3"); });
        Assert.Equal(nameof(OrgFabricEngine), rejected.ObjectName);
        var handoff = await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.SubmitExternalWithHandoffAsync(
            new OrgEnvelope("e3", "C", "Client", "Worker", "Work", Payload("C", 3))));
        Assert.Equal(nameof(OrgFabricEngine), handoff.ObjectName);
        var internalEmit = Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = engine.DispatchInternalOutboxEmitAsync("C", "Client", "Worker", "Work", Payload("C", 3), "e3");
        });
        Assert.Equal(nameof(OrgFabricEngine), internalEmit.ObjectName);
        var pending = await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.DeliverPendingAsync(
            new IngressHandoff(InboxOutcome.Committed, [], "")));
        Assert.Equal(nameof(OrgFabricEngine), pending.ObjectName);

        first.Release.TrySetResult();
        await turn1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(disposal.IsCompleted);
        second.Release.TrySetResult();
        await Task.WhenAll(turn2, disposal).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(10, engine.GetActorState("Worker", "A")!["last"]);
        Assert.Equal(20, engine.GetActorState("Worker", "B")!["last"]);
        Assert.Null(engine.GetActorState("Worker", "C"));

        var after = Assert.Throws<ObjectDisposedException>(() => { _ = Submit(engine, "C", 3, "e3"); });
        Assert.Equal(nameof(OrgFabricEngine), after.ObjectName);
        await engine.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_WaitsForHandoffAndStatelessTurns(bool stateless)
    {
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1);
        await using var engine = Engine(externs);
        var target = stateless ? "Direct" : "Worker";
        var turn = engine.SubmitExternalWithHandoffAsync(
            new OrgEnvelope("e1", "K", "Client", target, "Work", Payload("K", 1)));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = engine.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        gate.Release.TrySetResult();
        var handoff = await turn.WaitAsync(TimeSpan.FromSeconds(5));
        if (stateless)
        {
            Assert.Equal(InboxOutcome.StatelessCompleted, handoff.Outcome);
            Assert.Empty(handoff.Pending);
            Assert.Single(engine.GetExternalOutputs("K"));
        }
        else
        {
            Assert.Equal(InboxOutcome.Committed, handoff.Outcome);
            Assert.Single(handoff.Pending);
            Assert.Empty(engine.GetExternalOutputs("K"));
        }
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_CancelsAnExternThatCannotFinish_WithoutCommittingOrReportingASemaphore(bool ignoresCancellation)
    {
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1, ignoresCancellation);
        await using var engine = Engine(externs);
        var turn = Submit(engine, "K", 1, "e1");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = engine.DisposeAsync().AsTask();
        try
        {
            Assert.False(disposal.IsCompleted);
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            if (ignoresCancellation) Assert.False(turn.IsCompleted);
            gate.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, engine.GetActorState("Worker", "K")?["last"]);
            Assert.Empty(engine.GetExternalOutputs("K"));
            var rejected = Assert.Throws<ObjectDisposedException>(() => { _ = Submit(engine, "K", 1, "e2"); });
            Assert.Equal(nameof(OrgFabricEngine), rejected.ObjectName);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task ScheduledDispatch_AfterDisposalNamesTheEngine()
    {
        var externs = new BlockingExtern();
        await using var engine = Engine(externs);
        Func<CancellationToken, Task>? dispatch = null;
        engine.OnEnvelopeScheduled = (_, send) => dispatch = send;
        await engine.SubmitExternalAsync("K", "Client", "Relay", "Work", Payload("K", 1), "e1");
        Assert.NotNull(dispatch);
        await engine.DisposeAsync();

        var error = Assert.Throws<ObjectDisposedException>(() => { _ = dispatch(CancellationToken.None); });
        Assert.Equal(nameof(OrgFabricEngine), error.ObjectName);
        Assert.Null(engine.GetActorState("Worker", "K"));
    }
}
