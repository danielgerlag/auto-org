using System.Collections.Concurrent;
using System.Reflection;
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
        public bool ThrowsOnCancellation { get; init; }
        public bool ThrowsDisposedOnCancellation { get; init; }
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
            using var registration = ct.Register(() =>
            {
                gate.Cancelled.TrySetResult();
                if (gate.ThrowsOnCancellation) throw new InvalidOperationException("callback failure");
                if (gate.ThrowsDisposedOnCancellation) throw new ObjectDisposedException("adapter", "disposed callback failure");
            });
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

    private static OrgFabricEngine Engine(BlockingExtern externs, string source = Source, IReminderStore? reminders = null,
        IEnumerable<IOrgToolAdapter>? tools = null)
        => new(OrgBundle.Build(AorgParser.Parse(source), source), ProofPolicy.UnsafeUnverified,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            tools ?? [], new AutoRespondRoleTaskHandler(), externDispatcher: externs, reminderStore: reminders);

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

    [Fact]
    public async Task Submission_ShutdownDuringInputRecordingDoesNotRejectAnAdmittedTurn()
    {
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1);
        await using var engine = Engine(externs);
        Task? stopping = null;
        engine.OnSignal += signal =>
        {
            if (signal.CorrelationId == "K" && signal.Type == "node_status")
                stopping ??= engine.DisposeAsync().AsTask();
        };
        var turn = Submit(engine, "K", 1, "e1");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(stopping);
        Assert.False(stopping.IsCompleted);
        gate.Release.TrySetResult();
        await Task.WhenAll(turn, stopping).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, engine.GetActorState("Worker", "K")!["last"]);
        Assert.Single(engine.FlightLog, e => e.CorrelationId == "K" && e.EventKind == "EXTERNAL_IN");
    }

    [Fact]
    public async Task ScheduledSubmission_ShutdownDuringInputRecordingDoesNotRejectAnAdmittedTurn()
    {
        const string source = """
            org Disposal
              extern wait(n: Int) -> Int
              actor Worker[id: Id] {
                state { last: Int = 0 }
                on reminder nudge {
                  let result = extern wait(1)
                  last = result
                }
              }
            """;
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1);
        await using var engine = Engine(externs, source);
        await engine.ReminderDispatcher!.DisposeAsync();
        Task? stopping = null;
        engine.OnSignal += signal =>
        {
            if (signal.CorrelationId == "K" && signal.Type == "node_status")
                stopping ??= engine.DisposeAsync().AsTask();
        };
        var dispatch = typeof(OrgFabricEngine).GetMethod("DispatchReminderTickAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var turn = Assert.IsAssignableFrom<Task>(dispatch.Invoke(engine,
            [new DueReminderTick("Worker", "K", "nudge", "K", 1), CancellationToken.None]));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(stopping);
        Assert.False(stopping.IsCompleted);
        gate.Release.TrySetResult();
        await Task.WhenAll(turn, stopping).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, engine.GetActorState("Worker", "K")!["last"]);
        Assert.Single(engine.FlightLog, e => e.CorrelationId == "K" && e.EventKind == "EXTERNAL_IN");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationCallbackFailure_DoesNotSkipEngineCleanup(bool disposed)
    {
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1, ignoresCancellation: true)
        {
            ThrowsOnCancellation = !disposed,
            ThrowsDisposedOnCancellation = disposed
        };
        await using var engine = Engine(externs);
        var errors = new List<string>();
        engine.OnErrorLog = errors.Add;
        var turn = Submit(engine, "K", 1, "e1");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = engine.DisposeAsync().AsTask();
        try
        {
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(errors, e => e.Contains(disposed ? "disposed callback failure" : "callback failure", StringComparison.Ordinal));
            var rejected = await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.InternalDelivery.AcquireDeliverySlotAsync(false, CancellationToken.None));
            Assert.Equal(nameof(InternalDeliveryController), rejected.ObjectName);
            gate.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { gate.Release.TrySetResult(); }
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

    [Fact]
    public async Task Dispose_KeepsAStoredDeliveryPoolAliveUntilItsLateOutputReturns()
    {
        var externs = new BlockingExtern();
        var effect = externs.Gates[1] = new Gate(1);
        effect.Release.TrySetResult();
        await using var engine = Engine(externs);
        var handoff = await engine.SubmitExternalWithHandoffAsync(
            new OrgEnvelope("e1", "K", "Client", "Worker", "Work", Payload("K", 1)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DeliverExternalOutput += async (_, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            if (ct.IsCancellationRequested) cancelled.TrySetResult();
        };
        var delivery = engine.DeliverPendingAsync(handoff);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = engine.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(delivery.IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(engine.GetExternalOutputs("K"));
            var batch = Assert.Single(await engine.ActorStore.LoadAllAsync(engine.ActiveBundle.Spec.Actors.ToDictionary(a => a.Name)));
            Assert.Single(batch.PendingBatches);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Dispose_RejectsScheduledWorkAsSoonAsTheLastAdmissionIsReleased()
    {
        var engine = Engine(new BlockingExtern());
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = typeof(OrgFabricEngine).GetField("_disposeLock", flags)!.GetValue(engine)!;
        var enter = typeof(OrgFabricEngine).GetMethod("EnterDelivery", flags)!;
        var dispatch = typeof(OrgFabricEngine).GetMethod("DispatchTimerFireAsync", flags)!;
        var admission = Assert.IsAssignableFrom<IDisposable>(enter.Invoke(engine, [CancellationToken.None, true]));
        var disposal = engine.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);

        // Hold the same lock across drain and a timer callback; disposal's asynchronous continuation cannot get in between.
        lock (gate)
        {
            admission.Dispose();
            var error = Assert.Throws<TargetInvocationException>(() => dispatch.Invoke(engine,
                [new ScheduledTimerFire("Worker", "K", "tick", "K", "s", 1), CancellationToken.None]));
            Assert.Equal(nameof(OrgFabricEngine), Assert.IsType<ObjectDisposedException>(error.InnerException).ObjectName);
        }
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RecoveryWorker_RemainsLinkedToCallerAfterTheSweepReturns()
    {
        var externs = new BlockingExtern();
        var effect = externs.Gates[1] = new Gate(1);
        effect.Release.TrySetResult();
        await using var engine = Engine(externs);
        engine.RecoveryWait = TimeSpan.FromSeconds(2);
        await engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("e1", "K", "Client", "Worker", "Work", Payload("K", 1)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DeliverExternalOutput += async (_, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            if (ct.IsCancellationRequested) cancelled.TrySetResult();
        };
        using var caller = new CancellationTokenSource();
        var sweep = engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await sweep.WaitAsync(TimeSpan.FromSeconds(5)));
        caller.Cancel();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            release.TrySetResult();
            await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(engine.GetExternalOutputs("K"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AdmittedSchedulerContinuation_CanFinishDuringShutdown()
    {
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1);
        await using var engine = Engine(externs);
        Func<CancellationToken, Task>? dispatch = null;
        var scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnEnvelopeScheduled = (_, send) =>
        {
            dispatch = send;
            scheduled.TrySetResult();
        };
        await engine.SubmitExternalAsync("K", "Client", "Relay", "Work", Payload("K", 1), "e1");
        await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var active = Submit(engine, "A", 1, "e2");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = engine.DisposeAsync().AsTask();
        var continuation = dispatch!(CancellationToken.None);
        gate.Release.TrySetResult();
        await Task.WhenAll(active, continuation, disposal).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, engine.GetActorState("Worker", "K")!["last"]);
    }

    [Fact]
    public async Task ShutdownRejectsNewHandoffValidationButAdmittedValidationCanFinish()
    {
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1);
        await using var engine = Engine(externs);
        var active = Submit(engine, "A", 1, "e1");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = engine.DisposeAsync().AsTask();
        var rejected = await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.SubmitExternalWithHandoffAsync(
            new OrgEnvelope("e2", "K", "Client", "Worker", "Work", Payload("K", 1))));
        Assert.Equal(nameof(OrgFabricEngine), rejected.ObjectName);
        // Direct admission exposes the same ordering as shutdown between admission and validation.
        var enter = typeof(OrgFabricEngine).GetMethod("EnterDelivery", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var admitted = Assert.IsAssignableFrom<IDisposable>(enter.Invoke(engine, [CancellationToken.None, true]));
        var validate = typeof(OrgFabricEngine).GetMethod("ValidateSubmission", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(validate.Invoke(engine, ["K", "Work", Payload("K", 1), true]));
        gate.Release.TrySetResult();
        await active.WaitAsync(TimeSpan.FromSeconds(5));
        admitted.Dispose();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task LateOutputSubscriber_DoesNotStartAfterEarlierSubscriberIgnoresCancellation()
    {
        await using var engine = Engine(new BlockingExtern());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = 0;
        engine.DeliverExternalOutput += async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        };
        engine.DeliverExternalOutput += (_, _) =>
        {
            Interlocked.Increment(ref later);
            return Task.CompletedTask;
        };
        using var caller = new CancellationTokenSource();
        var delivery = engine.DeliverOutputAsync(new ExternalOutputEvent(DateTimeOffset.UtcNow, "e1", "K", "Worker", "Done", Payload("K", 1)), caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Volatile.Read(ref later));
        Assert.Empty(engine.GetExternalOutputs("K"));
    }

    [Fact]
    public async Task DirectOutputDelivery_IsCancelledByEngineShutdownAndRejectedAfterward()
    {
        await using var engine = Engine(new BlockingExtern());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DeliverExternalOutput += async (_, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            if (ct.IsCancellationRequested) cancelled.TrySetResult();
        };
        var output = new ExternalOutputEvent(DateTimeOffset.UtcNow, "e1", "K", "Worker", "Done", Payload("K", 1));
        var delivery = engine.DeliverOutputAsync(output, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = engine.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(delivery.IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(engine.GetExternalOutputs("K"));
            var error = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                engine.DeliverOutputAsync(output, CancellationToken.None));
            Assert.Equal(nameof(OrgFabricEngine), error.ObjectName);
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReminderShutdown_StopsWhenItsExternIgnoresCancellation_AndPollingReportsCancellation(bool auto)
    {
        const string source = """
            org Disposal
              actor Worker[id: Id] {
                state { last: Int = 0 }
                on reminder nudge {
                  let result = extern wait(1)
                  last = result
                }
              }
              extern wait(n: Int) -> Int
            """;
        var externs = new BlockingExtern();
        var gate = externs.Gates[1] = new Gate(1, ignoresCancellation: true);
        var reminders = new InMemoryReminderStore();
        if (!auto)
        {
            await using var manual = Engine(externs, source, reminders);
            await manual.ReminderDispatcher!.DisposeAsync();
            await reminders.ScheduleAsync("Worker", "K", "nudge", "K", TimeSpan.Zero);
            var poll = manual.PollDueRemindersAsync();
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposal = manual.DisposeAsync().AsTask();
            try
            {
                await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
                gate.Release.TrySetResult();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Single(await reminders.ListActiveAsync());
            }
            finally { gate.Release.TrySetResult(); }
            return;
        }
        await using var engine = Engine(externs, source, reminders);
        await reminders.ScheduleAsync("Worker", "K", "nudge", "K", TimeSpan.Zero);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = engine.DisposeAsync().AsTask();
        try
        {
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            gate.Release.TrySetResult();
            Assert.Equal(0, engine.GetActorState("Worker", "K")?["last"]);
            Assert.Single(await reminders.ListActiveAsync());
        }
        finally { gate.Release.TrySetResult(); }
    }

    private sealed class BlockingTool(Gate gate) : IOrgToolAdapter
    {
        public string ToolName => "Late";

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            using var registration = ct.Register(() => gate.Cancelled.TrySetResult());
            gate.Entered.TrySetResult();
            await gate.Release.Task.ConfigureAwait(false);
            if (ct.IsCancellationRequested) gate.Cancelled.TrySetResult();
            return "ok";
        }
    }

    [Fact]
    public async Task StatelessLateTool_DoesNotWriteMemoryOrReportCompletion()
    {
        const string source = """
            org Disposal
              msg Work(id: Id)
              memory Audit: log Internal
              group Writers { Audit: append }
              irreversible tool Late { call() -> Str }
              stateless actor Direct {
                memory Writers
                on m: Work from Client {
                  call Late.call()
                  append Audit("late")
                }
              }
            """;
        var gate = new Gate(1, ignoresCancellation: true);
        await using var engine = Engine(new BlockingExtern(), source, tools: [new BlockingTool(gate)]);
        var turn = engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("e1", "K", "Client", "Direct", "Work",
            new Dictionary<string, object?> { ["id"] = "K" }));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = engine.DisposeAsync().AsTask();
        try
        {
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            gate.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(engine.Memory.PeekCanonical("Audit"));
            Assert.Contains(engine.FlightLog, f => f.EventKind == "ACTOR_TURN");
        }
        finally { gate.Release.TrySetResult(); }
    }

    [Fact]
    public async Task ReminderBatch_DoesNotDispatchLaterTicksAfterAnIgnoredCancellation()
    {
        var reminders = new InMemoryReminderStore();
        await reminders.ScheduleAsync("Worker", "A", "nudge", "A", TimeSpan.Zero);
        await reminders.ScheduleAsync("Worker", "B", "nudge", "B", TimeSpan.Zero);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<string>();
        var scheduler = new ReminderScheduler(reminders, async (tick, ct) =>
        {
            calls.Enqueue(tick.Key);
            if (calls.Count == 1)
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                if (ct.IsCancellationRequested) cancelled.TrySetResult();
            }
        }, drainTimeout: TimeSpan.Zero);
        await using var cleanup = scheduler;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = scheduler.DisposeAsync().AsTask();
        try
        {
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            release.TrySetResult();
            Assert.Single(calls);
            Assert.Equal(2, (await reminders.ListActiveAsync()).Count);
        }
        finally { release.TrySetResult(); }
    }

    private sealed class CompletingReminderStore : IReminderStore
    {
        public InMemoryReminderStore Inner { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ScheduleAsync(string actorName, string key, string reminderName, string correlationId, TimeSpan after, TimeSpan? every = null, CancellationToken ct = default)
            => Inner.ScheduleAsync(actorName, key, reminderName, correlationId, after, every, ct);
        public Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
            => Inner.CancelAsync(actorName, key, reminderName, ct);
        public Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
            => Inner.PeekNextDueAsync(actorPrefix, ct);
        public Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
            => Inner.ClaimDueAsync(actorPrefix, ct);
        public Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
            => Inner.ListActiveAsync(actorPrefix, ct);
        public Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
            => Inner.StartWakeupListenerAsync(onEarlierDue, ct);
        public async Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct).ConfigureAwait(false);
            await Inner.CompleteAsync(tick, ct).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task ReminderAcknowledgement_IsPartOfEngineShutdownDrain()
    {
        const string source = """
            org Disposal
              actor Worker[id: Id] {
                state { last: Int = 0 }
                on reminder nudge { last = 1 }
              }
            """;
        var reminders = new CompletingReminderStore();
        await using var engine = Engine(new BlockingExtern(), source, reminders);
        await reminders.ScheduleAsync("Worker", "K", "nudge", "K", TimeSpan.Zero);
        await reminders.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = engine.DisposeAsync().AsTask();
        try
        {
            Assert.False(stopping.IsCompleted);
            reminders.Release.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, engine.GetActorState("Worker", "K")!["last"]);
            Assert.Empty(await reminders.ListActiveAsync());
        }
        finally { reminders.Release.TrySetResult(); }
    }
}
